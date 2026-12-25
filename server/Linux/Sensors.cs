using System.Globalization;

/// <summary>Linux readings from the kernel's hwmon files (/sys/class/hwmon). No root and no extra driver needed.
/// Same members as the Windows version in Windows/Sensors.cs.</summary>
sealed class SensorService : BackgroundService
{
    const string HwmonRoot = "/sys/class/hwmon";
    static readonly string[] CpuDrivers = ["coretemp", "k10temp", "zenpower", "cpu_thermal"]; // Intel, AMD, AMD, ARM
    static readonly string[] GpuDrivers = ["amdgpu", "nouveau", "xe", "i915"];

    sealed record Sensor(string Label, string Path);
    sealed record Chip(string Driver, string Dir, List<Sensor> Temps)
    {
        public bool HasHotspot => Temps.Any(t => t.Label == "junction");
        /// <summary>A sleeping secondary GPU (laptops) can't be read.</summary>
        public bool Asleep => ReadText(Path.Combine(Dir, "device/power/runtime_status")) == "suspended";
    }

    private readonly object _lock = new();
    private readonly string? _cpuName = ReadCpuName();
    private readonly Dictionary<string, string?> _gpuNames = [];
    private List<Chip> _chips = [];
    private DateTime _scanned = DateTime.MinValue;
    private TempSnapshot _snap = new(DateTime.UtcNow, new(null, null), new(null, null, null));

    /// <summary>The CPU's own temperature limit, when it reports one (Intel).</summary>
    public double? CpuMax { get; private set; }
    public TempSnapshot Snapshot { get { lock (_lock) return _snap; } }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try { Refresh(); } catch (Exception e) { Console.Error.WriteLine(e.Message); }
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    void Refresh()
    {
        lock (_lock)
        {
            // hwmon numbers can change when a driver reloads, so look again now and then.
            if (DateTime.UtcNow - _scanned > TimeSpan.FromSeconds(30)) { _chips = Scan(); _scanned = DateTime.UtcNow; }

            var cpu = _chips.Where(c => CpuDrivers.Contains(c.Driver)).OrderBy(c => Array.IndexOf(CpuDrivers, c.Driver)).FirstOrDefault();
            double? cpuTemp = null;
            if (cpu != null)
            {
                // Intel: the package sensor. AMD: Tdie is the real temperature, Tctl can include an offset.
                var main = cpu.Temps.FirstOrDefault(t => t.Label.StartsWith("Package id"))
                           ?? cpu.Temps.FirstOrDefault(t => t.Label == "Tdie")
                           ?? cpu.Temps.FirstOrDefault(t => t.Label == "Tctl");
                cpuTemp = main != null ? ReadTemp(main.Path) : cpu.Temps.Max(t => ReadTemp(t.Path));
                if (cpu.Driver == "coretemp" && main != null && ReadTemp(main.Path.Replace("_input", "_crit")) is >= 60 and <= 125 and var max)
                    CpuMax = Math.Round(max);
            }

            // With several GPUs, prefer an awake one that has a hotspot sensor (i.e. the dedicated card).
            var gpu = _chips.Where(c => GpuDrivers.Contains(c.Driver))
                .OrderBy(c => c.Asleep)
                .ThenByDescending(c => c.HasHotspot)
                .ThenBy(c => Array.IndexOf(GpuDrivers, c.Driver))
                .FirstOrDefault();
            double? hot = null, core = null;
            if (gpu != null)
            {
                var hs = gpu.Temps.FirstOrDefault(t => t.Label == "junction");
                var c = gpu.Temps.FirstOrDefault(t => t.Label == "edge") ?? gpu.Temps.FirstOrDefault(t => t != hs);
                hot = hs is null ? null : ReadTemp(hs.Path);
                core = c is null ? null : ReadTemp(c.Path);
            }

            if (cpu is null || gpu is null || cpuTemp is null || (hot ?? core) is null)
                _scanned = DateTime.UtcNow - TimeSpan.FromSeconds(25); // something is missing: rescan soon
            _snap = new(DateTime.UtcNow, new(_cpuName, cpuTemp), new(gpu is null ? null : GpuName(gpu), hot, core, gpu?.HasHotspot ?? false));
        }
    }

    public object ListSensors()
    {
        lock (_lock)
            return Scan().SelectMany(c => c.Temps.Select(t => new
            {
                hardware = CpuDrivers.Contains(c.Driver) ? _cpuName : GpuDrivers.Contains(c.Driver) ? GpuName(c) : c.Driver,
                hardwareType = c.Driver, sensor = t.Label, sensorType = "Temperature", value = ReadTemp(t.Path)
            })).ToList();
    }

    static List<Chip> Scan()
    {
        var chips = new List<Chip>();
        if (!Directory.Exists(HwmonRoot)) return chips;
        foreach (var dir in Directory.GetDirectories(HwmonRoot).Order())
        {
            if (ReadText(Path.Combine(dir, "name")) is not { } driver) continue;
            var temps = Directory.GetFiles(dir, "temp*_input").Order()
                .Select(f => new Sensor(ReadText(f.Replace("_input", "_label")) ?? Path.GetFileName(f)[..^"_input".Length], f))
                .ToList();
            if (temps.Count > 0) chips.Add(new(driver, dir, temps));
        }
        return chips;
    }

    static string? ReadText(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>hwmon temperatures are in thousandths of a degree.</summary>
    static double? ReadTemp(string path) =>
        int.TryParse(ReadText(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? Math.Round(v / 1000.0, 1) : null;

    static string? ReadCpuName()
    {
        try
        {
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim();
        }
        catch (IOException) { return null; }
    }

    string? GpuName(Chip gpu)
    {
        if (_gpuNames.TryGetValue(gpu.Dir, out var name)) return name;
        string? Id(string file) => ReadText(Path.Combine(gpu.Dir, "device", file))?.Replace("0x", "").ToLowerInvariant();
        return _gpuNames[gpu.Dir] = FindGpuName(Id("vendor"), Id("device"), Id("revision")) ?? $"GPU ({gpu.Driver})";
    }

    static string? FindGpuName(string? vendor, string? device, string? revision)
    {
        if (vendor is null || device is null) return null;
        try
        {
            // libdrm knows the exact AMD model, e.g. "73DF,	C1,	AMD Radeon RX 6700 XT"
            const string amd = "/usr/share/libdrm/amdgpu.ids";
            if (vendor == "1002" && File.Exists(amd))
                foreach (var line in File.ReadLines(amd))
                {
                    var p = line.Split(',', 3, StringSplitOptions.TrimEntries);
                    if (p.Length == 3 && p[0].Equals(device, StringComparison.OrdinalIgnoreCase)
                        && p[1].TrimStart('0').Equals(revision?.TrimStart('0'), StringComparison.OrdinalIgnoreCase)) return p[2];
                }

            // Otherwise the general PCI list: vendors start a line, their devices are indented by one tab.
            var pci = new[] { "/usr/share/hwdata/pci.ids", "/usr/share/misc/pci.ids" }.FirstOrDefault(File.Exists);
            if (pci is null) return null;
            var inVendor = false;
            foreach (var line in File.ReadLines(pci))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] != '\t') { if (inVendor) break; inVendor = line.StartsWith(vendor); }
                else if (inVendor && line.StartsWith("\t" + device)) return line[(device.Length + 1)..].Trim();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
