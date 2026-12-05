using Shubbak.Ipc;
using Shubbak.TestWindow;

namespace Shubbak.EndToEnd.Tests;

public sealed partial class WindowManagerSmokeTests
{
    [Fact]
    public void CliExplainsAndPreviewsWithoutMutatingAndUndoesOneLayout()
    {
        const string config = """
            general { reload-on-save #false; allow-config-edits-over-ipc #false; }
            animation { enabled #false; }
            workspaces { workspace "test"; }
            app "sample" { process "Shubbak.TestWindow"; class "ShubbakControlledTestWindow"; }
            rules { rule "only helpers" { match { !process "Shubbak.TestWindow"; }; do { ignore; }; }; }
            keybindings { bind "alt+shift+q" { close; }; }
            contexts { context "meeting" { bindings { bind "alt+shift+q" { }; }; }; }
            """;
        File.WriteAllText(_config, config);
        var ruleFile = Path.Combine(_state, "candidate.kdl");
        File.WriteAllText(ruleFile, "rule example { match { app sample; }; do { close; }; }");
        using var left = new ControlledWindow();
        using var right = new ControlledWindow();
        var daemon = StartDaemon();
        WaitFor(() => IpcClient.IsServerRunning(_pipe), StartupTimeout, "the isolated daemon", daemon);
        WaitForWindow(w => w.Handle == left.Handle, "first helper");
        WaitForWindow(w => w.Handle == right.Handle, "second helper");
        Assert.True(Send("command", "context --set meeting").Ok);
        var key = RunCli("explain-key alt+shift+q", RequestTimeout);
        Assert.Equal(0, key.Exit);
        Assert.Contains("Disarmed by context 'meeting'", key.Output, StringComparison.Ordinal);
        var preview = RunCli($"rule preview --file \"{ruleFile}\"", RequestTimeout);
        Assert.Equal(0, preview.Exit);
        Assert.Contains("2 matches", preview.Output, StringComparison.Ordinal);
        Assert.Contains($"0x{left.Handle:X}", preview.Output, StringComparison.Ordinal);
        Assert.Contains($"0x{right.Handle:X}", preview.Output, StringComparison.Ordinal);
        Assert.Equal(config, File.ReadAllText(_config));
        Assert.Equal(2, Query("windows", IpcJsonContext.Default.IReadOnlyListWindowInfo).Count);

        Assert.True(Send("command", "layout --set splitv").Ok);
        var palette = Query("palette", IpcJsonContext.Default.PaletteSnapshot);
        Assert.DoesNotContain(palette.Bindings, binding => binding.Context is not null);
        Assert.Contains(palette.ContextBindings!, binding => binding.Context == "meeting");
        Assert.Equal("layout", palette.UndoOperation);
        Assert.Equal(0, RunCli($"undo-layout --if-edit {palette.UndoRevision:N}", RequestTimeout).Exit);
        Assert.Equal("splith", Query("workspaces", IpcJsonContext.Default.IReadOnlyListWorkspaceInfo).Single(w => w.Focused).Layout);
        Assert.NotEqual(0, RunCli("undo-layout", RequestTimeout).Exit);
        Assert.Equal(0, RunCli("wm-exit", StopTimeout).Exit);
        WaitForExit(daemon, "test daemon exit");
    }
}
