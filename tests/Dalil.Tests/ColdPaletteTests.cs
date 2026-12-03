using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Dalil.Core;
using Shubbak.Ipc;
using Shubbak.Native;

namespace Dalil.Tests;

public sealed partial class ColdPaletteTests
{
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    private static partial int PostKey(nint window, uint message, nuint key, nint flags);

    [Fact]
    [Trait("Requires", "Foreground")]
    public Task FreshRowCanBeChosenWhileItsFirstIconReplyIsStillHeld() => Task.Run(WithDesktop);

    [Fact]
    public async Task ObsoletePixelsCannotRepopulateTheViewportAndOffscreenRowsAreNotFetched()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var posts = Channel.CreateUnbounded<Action>();
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var server = new IpcServer { PipeName = $"dalil-icons-{Guid.NewGuid():N}" };
        server.Start(request =>
        {
            requests.Enqueue(request.Payload ?? "<missing>");
            var icon = new WindowIcon(0, 32, 32, Convert.ToBase64String(new byte[4096]), "window");
            return Task.FromResult(new IpcResponse(request.Id, true, JsonSerializer.Serialize(icon, IpcJsonContext.Default.WindowIcon)));
        });
        await using var connection = new WmConnection { PipeName = server.PipeName };
        await using var icons = new WindowIcons(connection, action => posts.Writer.TryWrite(action));
        var model = new PaletteModel();
        model.SetEntries([new PaletteEntry("A", "", [], "a", IconHandle: 1), new PaletteEntry("B", "", [], "b", IconHandle: 2)]);
        icons.Update(model, 1, 18);
        Action late = await posts.Reader.ReadAsync(limit.Token);
        model.SelectAt(1);
        icons.Update(model, 1, 18);
        late(); // An already posted completion from the old viewport.
        Assert.Null(icons.Get(1));
        (await posts.Reader.ReadAsync(limit.Token))(); // Batch completed; service the newest viewport.
        icons.Update(model, 1, 18);
        (await posts.Reader.ReadAsync(limit.Token))();
        (await posts.Reader.ReadAsync(limit.Token))();
        Assert.Equal(18, icons.Get(2)?.Width);
        Assert.Equal(18 * 18 * 4, icons.RetainedBytes);
        icons.Forget(2);
        Assert.Equal(0, icons.RetainedBytes);
        icons.Update(model, 0, 0);
        Assert.Equal(["1 32", "2 32"], requests.ToArray());
    }

    // A named Windows mutex must be released on the very thread that took it.
    private static void WithDesktop()
    {
        using var desktop = new Mutex(false, @"Local\shubbak-tests-the-desktop");
        try { Assert.True(desktop.WaitOne(TimeSpan.FromMinutes(2))); } catch (AbandonedMutexException) { }
        nint foreground = Win32Window.GetForeground();
        try { RunAsync().GetAwaiter().GetResult(); }
        finally
        {
            if (foreground != 0 && Win32Window.Exists(foreground)) WindowActions.Focus(foreground);
            desktop.ReleaseMutex();
        }
    }

    private static async Task RunAsync()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var icon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chosen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        string instance = Guid.NewGuid().ToString("N");
        string dir = Directory.CreateTempSubdirectory("dalil-ready-").FullName;
        var state = new StateSnapshot([], [], [], null, null, false);
        var window = new WindowCandidate(42, "New result", "Test", "example", 42, false, true, null, "tiling", "none", "1", true, "screen", false, true, 1);
        await using var server = new IpcServer { PipeName = IpcProtocol.PipeNameForInstance(instance) };
        int reads = 0;
        var traffic = new System.Collections.Concurrent.ConcurrentQueue<string>();
        server.Start(async request =>
        {
            traffic.Enqueue($"{request.Method} {request.Payload}");
            if (request.Method == WindowIcon.Method)
            {
                icon.TrySetResult();
                await release.Task.WaitAsync(budget.Token);
                return new(request.Id, false);
            }
            if (request.Method == "command")
            {
                chosen.TrySetResult(request.Payload);
                return new(request.Id, true);
            }
            bool startup = Interlocked.Increment(ref reads) == 1;
            var snapshot = new PaletteSnapshot(state, startup ? [] : [window], [], [], [], [], [], []);
            first.TrySetResult();
            return new(request.Id, true, JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.PaletteSnapshot));
        });
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("SHUBBAK_TEST_DALIL_BINARY") ?? Path.Combine(AppContext.BaseDirectory, "dalil.exe")) { UseShellExecute = false };
        start.Environment[IpcProtocol.InstanceVariable] = instance;
        start.Environment["SHUBBAK_STATE_DIR"] = dir;
        string config = Path.Combine(dir, "config.kdl");
        await File.WriteAllTextAsync(config, "dalil { close-on-blur #false; show-icons #true; }", budget.Token);
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(config);
        string log = Path.Combine(dir, "test.log");
        start.ArgumentList.Add("--log-file");
        start.ArgumentList.Add(log);
        start.ArgumentList.Add("--log-level");
        start.ArgumentList.Add("debug");
        using Process child = Process.Start(start)!;
        try
        {
            await first.Task.WaitAsync(budget.Token);
            nint hwnd = Win32Window.EnumerateTopLevel().First(h => Win32Window.GetProcessId(h) == child.Id && Win32Window.GetClassName(h) == "DalilPaletteWindow");
            // Same best-effort foreground grant as the real signal publisher.
            Win32Foreground.AllowForeground((uint)child.Id);
            server.Publish("signal", SignalPayload.Payload("palette", ["windows"]));
            await icon.Task.WaitAsync(budget.Token);
            Assert.True(Win32Window.IsVisible(hwnd), "the test palette closed before the selection prerequisite");
            Assert.NotEqual(0, PostKey(hwnd, 0x0100, 0x0D, 1)); // Enter, addressed only to our test palette.
            try { Assert.Equal("focus-window 42", await chosen.Task.WaitAsync(TimeSpan.FromSeconds(2))); }
            catch (TimeoutException ex)
            {
                using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                throw new InvalidOperationException($"No selection while the icon was held. Palette 0x{hwnd:X}, " +
                    $"foreground 0x{Win32Window.GetForeground():X}, visible {Win32Window.IsVisible(hwnd)}; " +
                    $"traffic: {string.Join("; ", traffic)}. {await reader.ReadToEndAsync(budget.Token)}", ex);
            }
        }
        finally
        {
            release.TrySetResult();
            server.Publish(IpcProtocol.ShutdownTopic, ShutdownNotice.Payload(true));
            if (!child.WaitForExit(2000)) { child.Kill(); Assert.True(child.WaitForExit(5000)); }
            Directory.Delete(dir, true);
        }
    }
}
