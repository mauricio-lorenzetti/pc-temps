using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

static class WindowsMemory
{
    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    public static MemInfo? Ram()
    {
        var m = new MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return null;
        return MemInfo.FromBytes(m.TotalPhys - m.AvailPhys, m.TotalPhys) with
        {
            // Despite the name, "PageFile" is the commit limit: RAM plus page file.
            Committed = MemInfo.FromBytes(m.TotalPageFile - m.AvailPageFile, m.TotalPageFile)
        };
    }

    /// <summary>LibreHardwareMonitor reports video memory in MB. Not every card has the driver's own sensors,
    /// so fall back to the ones Windows provides.</summary>
    public static MemInfo? Vram(IHardware? gpu)
    {
        double? Mb(string name) => gpu?.Sensors.FirstOrDefault(s => s.SensorType == SensorType.SmallData
            && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
        var used = Mb("GPU Memory Used") ?? Mb("D3D Dedicated Memory Used");
        var total = Mb("GPU Memory Total") ?? Mb("D3D Dedicated Memory Total");
        if (used is null) return null;
        var shared = Mb("D3D Shared Memory Used");
        return MemInfo.FromBytes(used.Value * 1048576, total * 1048576) with
        {
            Shared = shared is null ? null : MemInfo.FromBytes(shared.Value * 1048576, Mb("D3D Shared Memory Total") * 1048576)
        };
    }
}
