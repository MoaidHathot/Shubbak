using Shubbak.Core.Commands;
using Shubbak.Core.Geometry;
using Shubbak.Core.Layouts;
using Shubbak.Core.Tree;
using Shubbak.Core.Wm;
using Shubbak.Tests;

namespace Shubbak.Core.Tests;

[Collection(AllocationChecks.Name)]
public sealed class LayoutUndoTests
{
    [Fact]
    public void UndoReturnsToLastEditNotNamedPresetAndNoOpsDoNotConsumeIt()
    {
        var wm = WmFixture.Create();
        var cmd = new CommandExecutor(wm);
        var a = wm.Open("editor");
        wm.Open("terminal");
        var ws = wm.FocusedWorkspace!;
        ws.SetChildRatio(a, .7);
        var preset = Arrangements.Capture(ws, "coding", DateTimeOffset.UtcNow)!;
        ws.SetChildRatio(a, .6);
        cmd.Execute(new EqualiseCommand());
        Assert.Equal(.5, a.SizeRatio, 8);
        cmd.Execute(new EqualiseCommand());
        cmd.Execute(new ResizeCommand(Axis.Vertical, .1)); // rejected
        wm.FocusWindow(a);
        Assert.Equal("equalise", ws.UndoOperation);
        Assert.True(cmd.Execute(new UndoLayoutCommand()).Succeeded);
        Assert.Equal(.6, a.SizeRatio, 8);
        Assert.False(wm.UndoLayout().Succeeded);
        wm.RestoreArrangement(preset);
        Assert.Equal(.7, a.SizeRatio, 8);
        Assert.Equal("restore arrangement", ws.UndoOperation);
        Assert.True(wm.UndoLayout().Succeeded);
        Assert.Equal(.6, a.SizeRatio, 8);
    }

    [Fact]
    public void RepeatsAreOneEditAndOtherWorkspacesAndAutomaticCommandsDoNotReplaceIt()
    {
        var wm = WmFixture.Create(workspaceNames: ["1", "2"]);
        var cmd = new CommandExecutor(wm);
        wm.Open("a");
        var b = wm.Open("b");
        for (int i = 0; i < 3; i++) cmd.Execute(new ResizeCommand(Axis.Horizontal, .1), gesture: 42);
        Assert.Equal(.8, b.SizeRatio, 8);
        Guid displayed = wm.FocusedWorkspace!.UndoRevision!.Value;
        wm.FocusWorkspace("2");
        Assert.False(wm.UndoLayout().Succeeded);
        cmd.Execute(new SetLayoutCommand("grid"));
        Assert.False(wm.UndoLayout(displayed).Succeeded);
        Assert.Equal("grid", wm.FocusedWorkspace!.Layout.Name);
        wm.FocusWorkspace("1");
        cmd.Execute(new SetLayoutCommand("splitv"), rememberLayout: false);
        Assert.Equal("resize", wm.FocusedWorkspace!.UndoOperation);
        Assert.True(wm.UndoLayout().Succeeded);
        Assert.Equal(.5, b.SizeRatio, 8);
        wm.FocusWorkspace("2");
        Assert.True(wm.UndoLayout().Succeeded);
    }

    [Fact]
    public void DragUndoRebuildsNestedSplitsWithoutClaimingReplacementWindows()
    {
        var wm = WmFixture.Create();
        var a = wm.Open("one");
        var b = wm.Open("two");
        wm.Split(SplitLayout.Vertical);
        var c = wm.Open("three");
        wm.Arrange();
        wm.DropWindow(a, c.Rect.X + c.Rect.Width / 2, c.Rect.Y + c.Rect.Height / 2);
        Assert.Equal("drag", wm.FocusedWorkspace!.UndoOperation);
        wm.UnmanageWindow(b);
        var replacement = wm.Open("two");
        Assert.True(wm.UndoLayout().Succeeded);
        Assert.Equal([a, c, replacement], wm.FocusedWorkspace.Children);
        Assert.Same(replacement, wm.FocusedWindow);
    }

    [Fact]
    public void UndoSkipsAWindowMovedAwayAndNeverAdoptsAReusedHandle()
    {
        var wm = WmFixture.Create(workspaceNames: ["1", "2"]);
        var cmd = new CommandExecutor(wm);
        var original = wm.Open("editor");
        var other = wm.Open("terminal");
        cmd.Execute(new SetLayoutCommand("grid"));
        wm.MoveToWorkspace("2");
        wm.UnmanageWindow(original);
        var replacement = new WindowNode(original.Handle, original.Identity);
        wm.ManageWindow(replacement);
        Assert.False(wm.UndoLayout().Succeeded);
        Assert.Null(wm.FocusedWorkspace!.UndoOperation);
        Assert.Equal("grid", wm.FocusedWorkspace.Layout.Name);
        Assert.Equal("2", other.Workspace!.Name);
        Assert.Same(replacement, Assert.Single(wm.FocusedWorkspace.Children));
    }

    [Fact]
    public void CheckpointAddsNoWarmedAllocationToRepeatedLayoutEdits()
    {
        var wm = WmFixture.Create();
        for (int i = 0; i < 20; i++) wm.Open("tile");
        var cmd = new CommandExecutor(wm);
        var cycle = new CycleLayoutCommand(true);
        long Measure(bool record)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++) cmd.Execute(cycle, rememberLayout: record);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
        Measure(false);
        Measure(true);
        Assert.Equal(Measure(false), Measure(true));
    }
}
