using System.Runtime.InteropServices;

namespace DoushaMediaCenter.Library;

/// <summary>How busy the computer is, 0..100; the graphics card's values are null without an NVIDIA driver.</summary>
public readonly record struct LoadSample(double? Cpu, ulong RamUsed, ulong RamTotal, double? Gpu, ulong? VramUsed, ulong? VramTotal)
{
    public double? Ram => Share(RamUsed, RamTotal);

    public double? Vram => VramUsed is { } used && VramTotal is { } total ? Share(used, total) : null;

    private static double? Share(ulong used, ulong total) => total == 0 ? null : 100.0 * used / total;
}

/// <summary>Reads CPU and memory from Windows and the first graphics card from its driver (NVML). Not for several threads at once.</summary>
public sealed class SystemLoad
{
    private (ulong Idle, ulong Total)? _last;
    private nint _device;

    public SystemLoad()
    {
        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out var device) == 0)
                _device = device;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
    }

    /// <summary>The CPU's value is the average since the last call; the first call has none.</summary>
    public LoadSample Read()
    {
        double? cpu = null;
        // Kernel time includes the idle time.
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var now = (Idle: idle, Total: kernel + user);
            if (_last is { } last)
                cpu = Busy(now.Idle - last.Idle, now.Total - last.Total);
            _last = now;
        }
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory))
            memory = default;
        double? gpu = null;
        ulong? used = null, total = null;
        if (_device != 0)
        {
            if (nvmlDeviceGetUtilizationRates(_device, out var rates) == 0)
                gpu = rates.Gpu;
            if (nvmlDeviceGetMemoryInfo(_device, out var vram) == 0)
                (used, total) = (vram.Used, vram.Total);
        }
        return new LoadSample(cpu, memory.TotalPhysical - memory.AvailablePhysical, memory.TotalPhysical, gpu, used, total);
    }

    internal static double? Busy(ulong idle, ulong total) => total == 0 ? null : Math.Clamp(100 - 100.0 * idle / total, 0, 100);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization
    {
        public uint Gpu, Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoMemory
    {
        public ulong Total, Free, Used;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private const string Nvml = "nvml.dll";

    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlInit_v2();

    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetUtilizationRates(nint device, out Utilization rates);

    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetMemoryInfo(nint device, out VideoMemory memory);
}
