using System.ComponentModel;
using System.Diagnostics;

static partial class Processes
{
    /// <summary>Private memory that is in RAM. Windows has no cheap exact figure, so take the smaller of the two it reports.</summary>
    static List<(string Name, double Bytes)> ReadAll()
    {
        var list = new List<(string, double)>();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try { if (p.Id != 0) list.Add((p.ProcessName, Math.Min(p.WorkingSet64, p.PrivateMemorySize64))); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { /* it just ended */ }
            }
        return list;
    }
}
