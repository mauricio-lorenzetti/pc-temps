/// <summary>RAM of one app: all its processes with the same name together.</summary>
sealed record AppMemory(string Name, int Count, double Used);

/// <summary>Who is using the RAM. Read only when a page asks, and shared between pages for a moment.
/// The platform part (ReadAll) is in Linux/Processes.cs and Windows/Processes.cs.</summary>
static partial class Processes
{
    const int Shown = 12;
    static readonly object Lock = new();
    static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(2);
    static (DateTime Time, List<AppMemory> Apps) _last;

    public static object Report(double? ramUsed)
    {
        List<AppMemory> apps;
        lock (Lock)
        {
            if (DateTime.UtcNow - _last.Time > MaxAge)
                _last = (DateTime.UtcNow, ReadAll().GroupBy(p => p.Name)
                    .Select(g => new AppMemory(g.Key, g.Count(), g.Sum(p => p.Bytes) / (1L << 30)))
                    .OrderByDescending(a => a.Used).ToList());
            apps = _last.Apps;
        }
        var rest = apps.Skip(Shown).ToList();
        return new
        {
            apps = apps.Take(Shown).Select(a => a with { Used = Math.Round(a.Used, 3) }),
            others = new { count = rest.Sum(a => a.Count), used = Math.Round(rest.Sum(a => a.Used), 3) },
            // Kernel, drivers, loaded program files and temporary files: in use, but not by one process.
            system = ramUsed is null ? (double?)null : Math.Round(Math.Max(0, ramUsed.Value - apps.Sum(a => a.Used)), 3)
        };
    }
}
