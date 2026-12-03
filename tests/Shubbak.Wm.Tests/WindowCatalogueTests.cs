using Shubbak.Config;
using Shubbak.Core.Commands;
using Shubbak.Core.Geometry;
using Shubbak.Core.Tree;
using Shubbak.Core.Wm;
using Shubbak.Ipc;
using Shubbak.Native;

namespace Shubbak.Wm.Tests;

/// <summary>
/// Describing the whole desktop, not just the part Shubbak arranges.
/// </summary>
/// <remarks>
/// <para>
/// The tree contains only managed windows, which makes it exactly the wrong place to
/// look for one that has gone missing. This is the query that answers "where did that
/// window go", so the cases that matter are the ones the tree cannot express.
/// </para>
/// <para>
/// Only the join is tested here. Discovery reads the live desktop, which cannot be
/// asserted against on a machine whose window list is whatever happens to be open.
/// </para>
/// </remarks>
public sealed class WindowCatalogueTests
{
    private static WindowCatalogue.Discovered Seen(
        nint handle,
        string title = "a window",
        ManageDecision decision = default,
        string concealment = "none") =>
        new(handle, title, "TestClass", "test", 4321, false, decision, concealment);

    private static WindowManager WithOneWorkspace()
    {
        var wm = new WindowManager();

        var bounds = new Rect(0, 0, 1920, 1080);
        var monitor = new MonitorNode("\\\\.\\DISPLAY1", bounds, bounds, 96);
        wm.AddMonitor(monitor);
        wm.AddWorkspace(new WorkspaceNode("1"), monitor);
        wm.ActivateWorkspace(monitor.Workspaces[0]);

        return wm;
    }

    [Fact]
    public void ExpandedAndNormalCatalogueShareDescriptionsButKeepDifferentMembershipAndOrder()
    {
        var wm = WithOneWorkspace();
        var registry = new WindowRegistry();
        var normal = Seen(5, decision: ManageDecision.Yes);
        var hidden = Seen(3, decision: ManageDecision.No(ExclusionReason.NotVisible), concealment: "hidden");
        var alsoNormal = Seen(2, decision: ManageDecision.Yes);
        List<WindowCatalogue.Discovered> wide = [Seen(8, "", ManageDecision.No(ExclusionReason.NoTitle)), normal, hidden,
            Seen(1, decision: ManageDecision.No(ExclusionReason.ToolWindow)), alsoNormal];
        List<WindowCandidate> ordinary = [];
        var all = WindowCatalogue.Join(wide, wm, registry, ordinary);
        Assert.Equal([8L, 5L, 1L, 2L], all.Select(w => w.Handle));
        Assert.Equal([5L, 2L], ordinary.Select(w => w.Handle));
        Assert.Same(all[1], ordinary[0]);
    }

    [Fact]
    public void AnUnmanagedWindowCarriesTheReasonItWasPassedOver()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        IReadOnlyList<WindowCandidate> described = WindowCatalogue.Join(
            [Seen(0x100, decision: ManageDecision.No(ExclusionReason.Elevated))], wm, registry);

        WindowCandidate only = Assert.Single(described);

        Assert.False(only.Managed);
        Assert.NotNull(only.ExclusionReason);

        // The reason is the whole value of the query. "Not managed" alone leaves the
        // user exactly where they started; "runs at a higher integrity level" tells
        // them what to do about it.
        Assert.Contains("integrity level", only.ExclusionReason, StringComparison.Ordinal);
        Assert.Null(only.Workspace);
        Assert.Null(only.State);
    }

    [Fact]
    public void TheFiltersVerdictSaysWhetherARuleCouldOverturnIt()
    {
        // A client composing a `manage` rule needs to know whether the rule would do
        // anything. The filter's heuristics can be argued with; its facts cannot.
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        IReadOnlyList<WindowCandidate> described = WindowCatalogue.Join(
            [
                Seen(0x100, decision: ManageDecision.No(ExclusionReason.ToolWindow)),
                Seen(0x200, decision: ManageDecision.No(ExclusionReason.CloakedByShell)),
                Seen(0x300, decision: ManageDecision.Yes),
            ],
            wm, registry);

        Assert.Equal(false, described[0].Manageable);
        Assert.Equal(true, described[0].Overridable);

        Assert.Equal(false, described[1].Manageable);
        Assert.Equal(false, described[1].Overridable);

        // Nothing to override when the answer was yes.
        Assert.Equal(true, described[2].Manageable);
        Assert.Null(described[2].Overridable);
    }

    [Fact]
    public void BeingManagedOverrulesTheFilter()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        var node = new WindowNode(0x200, new WindowIdentity
        {
            Title = "managed", ProcessName = "test", ClassName = "TestClass",
        });

        wm.ManageWindow(node);
        registry.Adopt(0x200, node);

        // The filter's verdict on a window Shubbak has concealed itself. Every window
        // on an inactive workspace reads exactly like this, because cloaking is how
        // they are concealed - so trusting the filter here would tell the user that
        // every window not currently on screen had been excluded.
        IReadOnlyList<WindowCandidate> described = WindowCatalogue.Join(
            [Seen(0x200, decision: ManageDecision.No(ExclusionReason.CloakedByShell), concealment: "cloaked")],
            wm,
            registry);

        WindowCandidate only = Assert.Single(described);

        Assert.True(only.Managed);
        Assert.Null(only.ExclusionReason);
        Assert.Equal("1", only.Workspace);
        Assert.Equal("cloaked", only.Concealment);
    }

    [Fact]
    public void ConcealmentIsReportedAsAMechanism()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        IReadOnlyList<WindowCandidate> described = WindowCatalogue.Join(
            [
                Seen(0x1, concealment: "none"),
                Seen(0x2, concealment: "cloaked"),
                Seen(0x4, concealment: "minimised"),
            ],
            wm,
            registry);

        // Ways of being off screen that are not interchangeable. Minimised is the
        // user's own doing and the taskbar shows it; cloaked is recoverable and
        // usually Shubbak's or the shell's doing.
        Assert.Equal(["none", "cloaked", "minimised"], described.Select(w => w.Concealment));
    }

    [Fact]
    public void AHiddenWindowNobodyManagesIsNotWorthListing()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        IReadOnlyList<WindowCandidate> described =
            WindowCatalogue.Join([Seen(0x1, concealment: "hidden")], wm, registry);

        // An application's own business: a console the process detached from, a
        // helper parked out of sight. There are around a hundred of these on an
        // ordinary desktop, and burying the list under them makes the query useless
        // for the thing it exists to do.
        Assert.Empty(described);
    }

    [Fact]
    public void AHiddenWindowShubbakManagesIsTheWholePoint()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        var node = new WindowNode(0x500, new WindowIdentity
        {
            Title = "hidden by hide-method", ProcessName = "test", ClassName = "TestClass",
        });

        wm.ManageWindow(node);
        registry.Adopt(0x500, node);

        IReadOnlyList<WindowCandidate> described =
            WindowCatalogue.Join([Seen(0x500, concealment: "hidden")], wm, registry);

        // The opposite case, and only the tree can tell them apart. Concealed by
        // hide-method "hide", this window cannot be found any other way - not by
        // Alt+Tab, not from the taskbar. It is exactly what the query is for.
        WindowCandidate only = Assert.Single(described);
        Assert.True(only.Managed);
        Assert.Equal("hidden", only.Concealment);
    }

    [Fact]
    public void AWindowThatPassesTheFilterAndIsStillNotManagedSaysSomethingUseful()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        IReadOnlyList<WindowCandidate> described =
            WindowCatalogue.Join([Seen(0x600, decision: ManageDecision.Yes)], wm, registry);

        WindowCandidate only = Assert.Single(described);

        // The filter's own word for this is "manageable", which reported alongside
        // "unmanaged" is a contradiction the user cannot act on. It said exactly that
        // for 57 of 119 windows on a real desktop.
        Assert.False(only.Managed);
        Assert.NotNull(only.ExclusionReason);
        Assert.DoesNotContain("manageable", only.ExclusionReason, StringComparison.Ordinal);
    }

    [Fact]
    public void AWindowExcludedByARuleSaysHowToGetItBack()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        WindowRule rule = Assert.Single(ConfigLoader.Load("""
            rules {
                rule "leave Teams alone" { match { process "ms-teams" } do { ignore } }
            }
            """).Config.Rules);
        registry.Exclude(0x700, WindowExclusion.ByRule(rule));

        IReadOnlyList<WindowCandidate> described =
            WindowCatalogue.Join([Seen(0x700, decision: ManageDecision.Yes)], wm, registry);

        WindowCandidate only = Assert.Single(described);

        // The registry knows what the filter cannot: this window passes every test
        // and is absent because somebody said so.
        Assert.Contains("leave Teams alone", only.ExclusionSummary!, StringComparison.Ordinal);
        Assert.Contains("line 2", only.ExclusionSummary!, StringComparison.Ordinal);
        Assert.Contains("Manage it", only.ExclusionReason!, StringComparison.Ordinal);
        Assert.Equal("leave Teams alone", only.Management?.Rule?.Name);
    }

    [Fact]
    public void AManualReleaseIsNotMisreportedAsARule()
    {
        var registry = new WindowRegistry();
        registry.SetOverride(42, WindowManagementMode.Unmanaged);

        WindowCandidate window = Assert.Single(WindowCatalogue.Join(
            [Seen(42, "Recap | Microsoft Teams", ManageDecision.Yes)], WithOneWorkspace(), registry));

        Assert.False(window.Managed);
        Assert.Equal(true, window.Manageable);
        Assert.Equal("released by you", window.ExclusionSummary);
        Assert.Equal("unmanaged", window.Management?.Mode);
        Assert.Null(window.Management?.Rule);
        Assert.DoesNotContain("excluded by a rule", window.ExclusionReason!, StringComparison.Ordinal);
        Assert.Contains("Restore default management", window.ExclusionReason!, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRuleThatExcludedAWindowIsRememberedEvenAfterItsTitleChanges()
    {
        var engine = new RuleEngine();
        engine.Load(ConfigLoader.Load("""
            rules { rule "ignore loading" { match { title "Loading" } do { ignore } } }
            """).Config);
        var attributes = new WindowAttributes("Loading", "TeamsWebView", "ms-teams", null);
        var registry = new WindowRegistry();
        registry.Exclude(42, WindowExclusion.ByRule(engine.IgnoringRule(attributes)!));

        Assert.Null(engine.IgnoringRule(attributes with { Title = "Recap" }));
        WindowCandidate window = Assert.Single(WindowCatalogue.Join(
            [Seen(42, "Recap", ManageDecision.Yes)], WithOneWorkspace(), registry));
        Assert.Equal("ignore loading", window.Management?.Rule?.Name);

        registry.ForgetVerdicts();
        Assert.Null(registry.DescribeManagement(42, ManageDecision.Yes).Rule);
    }

    [Fact]
    public void MembershipTravelsWithTheWindow()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        var node = new WindowNode(0x800, new WindowIdentity
        {
            Title = "tagged", ProcessName = "test", ClassName = "TestClass",
        });

        wm.ManageWindow(node);
        registry.Adopt(0x800, node);

        wm.FocusWindow(node);
        wm.Tag("2", TagMode.Add);

        WindowCandidate only = Assert.Single(WindowCatalogue.Join([Seen(0x800)], wm, registry));

        // A tagged window relocates to whichever of its workspaces was activated last,
        // so it appears to follow the user around. Nothing could see that it was
        // tagged: the DTO reported Sticky and stopped, which is a different thing.
        Assert.NotNull(only.Tags);
        Assert.Contains("2", only.Tags!);
    }

    [Fact]
    public void AnUntaggedWindowCarriesNoTags()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        var node = new WindowNode(0x801, new WindowIdentity
        {
            Title = "plain", ProcessName = "test", ClassName = "TestClass",
        });

        wm.ManageWindow(node);
        registry.Adopt(0x801, node);

        WindowCandidate only = Assert.Single(WindowCatalogue.Join([Seen(0x801)], wm, registry));

        // Null rather than empty, so the field is omitted from the payload entirely
        // for the overwhelming majority of windows that have no membership at all.
        Assert.Null(only.Tags);
    }

    [Fact]
    public void TheFocusedWindowIsMarkedAndCarriesItsRecency()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        var first = new WindowNode(0x300, new WindowIdentity
        {
            Title = "first", ProcessName = "test", ClassName = "TestClass",
        });

        var second = new WindowNode(0x301, new WindowIdentity
        {
            Title = "second", ProcessName = "test", ClassName = "TestClass",
        });

        wm.ManageWindow(first);
        wm.ManageWindow(second);
        registry.Adopt(0x300, first);
        registry.Adopt(0x301, second);

        wm.FocusWindow(first);
        wm.FocusWindow(second);

        IReadOnlyList<WindowCandidate> described =
            WindowCatalogue.Join([Seen(0x300), Seen(0x301)], wm, registry);

        WindowCandidate a = described.Single(w => w.Handle == 0x300);
        WindowCandidate b = described.Single(w => w.Handle == 0x301);

        Assert.False(a.Focused);
        Assert.True(b.Focused);

        // Recency is what lets a client put the likely answer first. Without it the
        // only orderings available are the z-order, which a concealed window is not
        // meaningfully in, and the title, which nobody remembers.
        Assert.True(b.FocusSequence > a.FocusSequence);
    }

    [Fact]
    public void AWindowKnownToTheRegistryButNotOnAWorkspaceIsStillDescribed()
    {
        WindowManager wm = WithOneWorkspace();
        var registry = new WindowRegistry();

        // Adopted by the registry but never inserted into the tree. Reachable during
        // adoption, and the join must not assume the two are always in step - a null
        // dereference here would take the whole query down.
        var orphan = new WindowNode(0x400, new WindowIdentity
        {
            Title = "orphan", ProcessName = "test", ClassName = "TestClass",
        });

        registry.Adopt(0x400, orphan);

        WindowCandidate only = Assert.Single(WindowCatalogue.Join([Seen(0x400)], wm, registry));

        Assert.True(only.Managed);
        Assert.Null(only.Workspace);
        Assert.False(only.WorkspaceDisplayed);
    }
}
