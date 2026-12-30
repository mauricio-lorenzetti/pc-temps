/// <summary>Lowest, average and highest value of one reading since the server started.</summary>
sealed class MetricStats
{
    private double _sum;
    private long _n;
    public double? Min { get; private set; }
    public DateTime? MinAt { get; private set; }
    public double? Max { get; private set; }
    public DateTime? MaxAt { get; private set; }
    public double? Avg => _n == 0 ? null : Math.Round(_sum / _n, 2);

    /// <summary>Zero and missing values are failed readings, not real ones.</summary>
    public void Add(double? value, DateTime time)
    {
        if (value is not > 0) return;
        var v = value.Value;
        if (Min is null || v < Min) { Min = v; MinAt = time; }
        if (Max is null || v > Max) { Max = v; MaxAt = time; }
        _sum += v; _n++;
    }

    public object ToJson() => new { min = Min, minAt = MinAt, avg = Avg, max = Max, maxAt = MaxAt };
}

/// <summary>Statistics of this run of the server, the same for every device that opens the page.
/// They start over when PC Temps starts, or with the page's Reset button.</summary>
sealed class RunStats
{
    private readonly object _lock = new();
    private DateTime _since = DateTime.UtcNow;
    private MetricStats _cpu = new(), _gpu = new(), _ram = new(), _vram = new();

    /// <summary>Starts over from the current reading.</summary>
    public void Reset(TempSnapshot current)
    {
        lock (_lock)
        {
            _since = DateTime.UtcNow;
            (_cpu, _gpu, _ram, _vram) = (new(), new(), new(), new());
            Add(current);
        }
    }

    public void Add(TempSnapshot s)
    {
        lock (_lock)
        {
            _cpu.Add(s.Cpu.Temp, s.Timestamp);
            _gpu.Add(s.Gpu.Hotspot, s.Timestamp);
            _ram.Add(s.Ram?.Used, s.Timestamp);
            _vram.Add(s.Vram?.Used, s.Timestamp);
        }
    }

    public object ToJson()
    {
        lock (_lock) return new { since = _since, cpu = _cpu.ToJson(), gpu = _gpu.ToJson(), ram = _ram.ToJson(), vram = _vram.ToJson() };
    }
}
