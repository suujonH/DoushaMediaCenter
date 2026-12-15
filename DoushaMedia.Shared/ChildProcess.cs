using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DoushaMedia.Shared;

/// <summary>
/// Starts the tools the apps run (ffmpeg, ffprobe, Python). They end when the app does, also when it crashes or is killed:
/// they are in a Windows job whose only handle the app holds. They run below normal priority (what Python starts inherits it),
/// so the computer stays responsive. Not for programs that should outlive the app (browser, Explorer).
/// </summary>
public static class ChildProcess
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    // Never closed: Windows does that when the app is gone.
    private static readonly Lazy<IntPtr> Job = new(CreateJob);

    public static Process? Start(ProcessStartInfo info)
    {
        var process = Process.Start(info);
        if (process != null)
        {
            Tie(process);
            LowerPriority(process);
        }
        return process;
    }

    private static void LowerPriority(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It has already ended.
        }
    }

    /// <summary>Makes a started process end with the app.</summary>
    public static void Tie(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            if (Job.Value != IntPtr.Zero && !AssignProcessToJobObject(Job.Value, process.Handle) && !process.HasExited)
                SharedLog.Warning("Process", $"{process.Id} is not tied to the app: error {Marshal.GetLastPInvokeError()}");
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It has already ended.
        }
    }

    private static IntPtr CreateJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new ExtendedLimits { Basic = { LimitFlags = KillOnJobClose } };
        if (job != IntPtr.Zero && SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()))
            return job;
        SharedLog.Warning("Process", $"Could not create the job for child processes: error {Marshal.GetLastPInvokeError()}");
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, ref ExtendedLimits limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
