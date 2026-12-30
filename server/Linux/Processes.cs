using System.Globalization;

static partial class Processes
{
    /// <summary>Programs that run other programs: the process name says more than the file name.</summary>
    static readonly string[] Hosts = ["python", "node", "electron", "java", "perl", "ruby", "bash", "sh", "zsh", "fish", "wine", "mono", "dotnet", "bwrap"];

    /// <summary>Memory that would be freed if the process closed, without file cache, so the total matches "used".</summary>
    static List<(string Name, double Bytes)> ReadAll()
    {
        var list = new List<(string, double)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out _)) continue;
            try
            {
                // Exact share, with shared memory divided between its users. Only readable for the user's own processes.
                var kb = Sum(Path.Combine(dir, "smaps_rollup"), "Pss_Anon:", "Pss_Shmem:") ?? Sum(Path.Combine(dir, "status"), "RssAnon:");
                if (kb is > 0) list.Add((Name(dir), kb.Value * 1024));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* it just ended */ }
        }
        return list;
    }

    static double? Sum(string file, params string[] keys)
    {
        try
        {
            double? sum = null;
            foreach (var line in File.ReadLines(file))
                if (keys.Any(k => line.StartsWith(k)) && double.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^2], CultureInfo.InvariantCulture, out var v))
                    sum = (sum ?? 0) + v;
            return sum;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static string Name(string dir)
    {
        var comm = File.ReadAllText(Path.Combine(dir, "comm")).Trim(); // cut to 15 characters by the kernel
        string? exe = null;
        try { exe = Path.GetFileName(new FileInfo(Path.Combine(dir, "exe")).LinkTarget)?.Replace(" (deleted)", ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (!string.IsNullOrEmpty(exe) && !char.IsDigit(exe[0]) && !Hosts.Any(h => exe.StartsWith(h, StringComparison.OrdinalIgnoreCase))) return exe;

        // Another user's process, or a host program: complete the cut name from the command line when it matches.
        var arg0 = Path.GetFileName(File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0')[0]);
        return comm.Length == 15 && arg0.StartsWith(comm) ? arg0 : comm;
    }
}
