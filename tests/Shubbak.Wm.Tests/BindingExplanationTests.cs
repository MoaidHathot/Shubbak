using Shubbak.Config;
using Shubbak.Ipc;

namespace Shubbak.Wm.Tests;

public sealed class BindingExplanationTests
{
    private static InspectionReport Explain(BindingTable table, string chord, IReadOnlyList<ContextDefinition> active,
        bool suspended = false, string? resume = null)
    {
        Assert.True(KeyParser.TryParse(chord, default, out var key, out _));
        return table.Explain(key, active, suspended, resume);
    }

    [Fact]
    public void ReportsRealDefaultAndWinningContextWithSourceAndExpandedArguments()
    {
        var config = ConfigLoader.Load("""
            workspaces { workspace "2"; }
            keybindings {
                for-each "workspace" { bind "alt+{name}" { focus --workspace "{name}"; }; }
            }
            contexts {
                context "call" { bindings { bind "alt+2" { signal "call"; }; }; }
                context "meeting" { bindings { bind "alt+2" { }; }; }
            }
            """).Config;
        var table = new BindingTable();
        table.Load(config);
        table.SetOverlay(ContextCascade.Apply(config, config.Contexts).OverlayBindings);
        var report = Explain(table, "alt+2", config.Contexts);
        Assert.Contains(report.Lines, l => l.Label == "Normally" && l.Value.Contains("focus --workspace 2 (default bindings, line 3"));
        Assert.Contains(report.Lines, l => l.Label == "Currently" && l.Value.Contains("Disarmed by context 'meeting', line 7"));
    }

    [Fact]
    public void GenericQueryShowsDifferentPhysicalWinnersAndAnExplicitSideIsExact()
    {
        var table = new BindingTable();
        table.Load(ConfigLoader.Load("""
            keybindings {
                bind "ctrl+h" { signal "generic" }
                bind "lctrl+h" { signal "left" }
            }
            """).Config);
        var report = Explain(table, "ctrl+h", []);
        Assert.Contains(report.Lines, l => l.Label == "Currently (LeftControl)" && l.Value.StartsWith("signal left", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Label == "Currently (RightControl)" && l.Value.StartsWith("signal generic", StringComparison.Ordinal));
        Assert.Contains(Explain(table, "rctrl+h", []).Lines, l => l.Label == "Currently" && l.Value.StartsWith("signal generic", StringComparison.Ordinal));
    }

    [Fact]
    public void ModesSuspendAndAltGrAreNotMistakenForRunningDefaultCommands()
    {
        var table = new BindingTable();
        table.Load(ConfigLoader.Load("""
            keybindings { bind "altgr+q" release=#true { close; }; }
            binding-modes { mode "blocked" { bind "esc" { wm-disable-binding-mode; }; }; }
            """).Config);
        Assert.Contains(Explain(table, "altgr+q", []).Lines, l => l.Label == "Currently" && l.Value.Contains("on release"));
        Assert.Contains(Explain(table, "ctrl+alt+q", []).Lines, l => l.Label == "Currently" && l.Value.Contains("passed through"));
        Assert.True(table.SetMode("blocked"));
        Assert.Contains(Explain(table, "altgr+q", []).Lines, l => l.Label == "Currently" && l.Value.Contains("Swallowed by mode 'blocked'"));
        Assert.Contains(Explain(table, "altgr+q", [], true, "alt+r").Lines, l => l.Label == "Currently" && l.Value.Contains("Windows watches alt+r"));
    }
}
