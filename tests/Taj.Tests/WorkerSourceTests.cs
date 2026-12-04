using System.Diagnostics;
using System.Globalization;
using Shubbak.Core.Processes;
using Shubbak.Native;
using Shubbak.TestWindow;
using Taj.Core.Sources;

namespace Taj.Tests;

public sealed class WorkerSourceTests
{
    [Fact]
    public Task AJobOwnedSourcePublishesAndStopsItsGrandchild() =>
        CheckSourceAsync(Win32WorkerProcess.Start, TimeSpan.FromSeconds(15));

    [Fact]
    public Task DisposingStopsTheProgramItStarted() =>
        CheckSourceAsync(null, TimeSpan.FromSeconds(30)); // Exercise ProcessSource's portable tree-kill fallback.

    private static async Task CheckSourceAsync(Func<ProcessStartInfo, WorkerProcess>? start, TimeSpan readyBudget)
    {
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new ProcessSource("worker", WorkerTree.CommandLine, startProcess: start);
        source.Changed += value =>
        {
            if (int.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && pid > 0)
                ready.TrySetResult(pid);
            else ready.TrySetException(new InvalidOperationException($"Expected a grandchild PID, got '{value.Value}'."));
        };
        source.Start();
        int childId = await ready.Task.WaitAsync(readyBudget);
        using Process child = Process.GetProcessById(childId);
        Assert.False(child.HasExited);
        Task exited = child.WaitForExitAsync();
        try
        {
            var elapsed = Stopwatch.StartNew();
            source.Dispose();
            elapsed.Stop();
            await exited.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(child.HasExited);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"dispose took {elapsed.Elapsed.TotalMilliseconds:F0} ms");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); await exited.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
    }
}
