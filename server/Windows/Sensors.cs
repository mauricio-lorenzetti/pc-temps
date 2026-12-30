using LibreHardwareMonitor.Hardware;

/// <summary>Windows readings through LibreHardwareMonitor. The Linux version is in Linux/Sensors.cs.</summary>
sealed class SensorService : BackgroundService
{
    private readonly object _lock = new();
    private readonly Computer _computer = new() { IsCpuEnabled = true, IsGpuEnabled = true };
    private TempSnapshot _snap = new(DateTime.UtcNow, new(null, null), new(null, null, null));
    /// <summary>The CPU's own temperature limit, when it reports one (Intel: reading + distance to limit).</summary>
    public double? CpuMax { get; private set; }
    public TempSnapshot Snapshot { get { lock (_lock) return _snap; } }
    /// <summary>Min, average and max since the server started.</summary>
    public RunStats Stats { get; } = new();

    static double? R(float? v) => v is float f && !float.IsNaN(f) ? Math.Round(f, 1) : null;

    static IEnumerable<IHardware> All(IHardware h)
    {
        yield return h;
        foreach (var s in h.SubHardware) foreach (var x in All(s)) yield return x;
    }

    static void UpdateAll(IHardware h) { h.Update(); foreach (var s in h.SubHardware) UpdateAll(s); }

    public override Task StartAsync(CancellationToken ct)
    {
        lock (_lock) _computer.Open();
        return base.StartAsync(ct);
    }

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
            foreach (var h in _computer.Hardware) UpdateAll(h);
            var all = _computer.Hardware.SelectMany(All).ToList();

            var cpu = all.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            double? cpuTemp = null;
            if (cpu != null)
            {
                var temps = cpu.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue).ToList();
                const string distance = " Distance to TjMax";
                var left = temps.FirstOrDefault(s => s.Name.EndsWith(distance) && s.Value > 0);
                var core0 = left is null ? null : temps.FirstOrDefault(s => s.Name == left.Name[..^distance.Length]);
                if (core0?.Value is > 0) CpuMax = Math.Round(core0.Value.Value + left!.Value!.Value);
                temps.RemoveAll(s => s.Name.EndsWith(distance)); // a margin, not a temperature

                var pkg = temps.FirstOrDefault(s => s.Name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase));
                if (pkg != null) cpuTemp = R(pkg.Value);
                else
                {
                    var cores = temps.Where(s => s.Name.StartsWith("Core", StringComparison.OrdinalIgnoreCase)).ToList();
                    var pool = cores.Count > 0 ? cores : temps;
                    if (pool.Count > 0) cpuTemp = R(pool.Max(s => s.Value));
                }
            }

            // With several GPUs, prefer one that has a hotspot sensor (i.e. the dedicated card), then NVIDIA, then AMD.
            static bool IsHotspot(ISensor s) => s.SensorType == SensorType.Temperature &&
                (s.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("Junction", StringComparison.OrdinalIgnoreCase));
            var gpu = all.Where(h => h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel)
                .OrderByDescending(h => h.Sensors.Any(IsHotspot))
                .ThenBy(h => h.HardwareType switch { HardwareType.GpuNvidia => 0, HardwareType.GpuAmd => 1, _ => 2 })
                .FirstOrDefault();
            var hasHotspot = gpu?.Sensors.Any(IsHotspot) ?? false;
            double? hot = null, core = null;
            if (gpu != null)
            {
                var temps = gpu.Sensors.Where(s => s.SensorType == SensorType.Temperature).ToList();
                var hs = temps.FirstOrDefault(IsHotspot);

                var c = temps.FirstOrDefault(s => s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase))
                        ?? temps.FirstOrDefault();
                hot = R(hs?.Value); core = R(c?.Value);
            }
            _snap = new(DateTime.UtcNow, new(cpu?.Name, cpuTemp), new(gpu?.Name, hot, core, hasHotspot),
                        WindowsMemory.Ram(), WindowsMemory.Vram(gpu));
            Stats.Add(_snap);
        }
    }

    public object ListSensors()
    {
        lock (_lock)
            return _computer.Hardware.SelectMany(All).SelectMany(h => h.Sensors.Select(s => new
            {
                hardware = h.Name, hardwareType = h.HardwareType.ToString(),
                sensor = s.Name, sensorType = s.SensorType.ToString(), value = s.Value
            })).ToList();
    }

    public override Task StopAsync(CancellationToken ct)
    {
        var t = base.StopAsync(ct);
        lock (_lock) _computer.Close();
        return t;
    }
}
