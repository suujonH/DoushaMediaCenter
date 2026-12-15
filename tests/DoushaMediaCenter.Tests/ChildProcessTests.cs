using System.Diagnostics;
using DoushaMedia.Shared;

namespace DoushaMediaCenter.Tests;

public sealed class ChildProcessTests
{
    [Fact]
    public void Tools_run_below_normal_priority()
    {
        using var process = ChildProcess.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;
        try
        {
            process.Refresh();
            Assert.Equal(ProcessPriorityClass.BelowNormal, process.PriorityClass);
        }
        finally
        {
            process.Kill();
        }
    }
}
