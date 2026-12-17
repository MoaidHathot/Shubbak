using System.Text.Json;
using Shubbak.Core.Geometry;
using Shubbak.Ipc;
using Shubbak.Ui.Layout;
using Taj.Core.Widgets;

namespace Taj.Core.Tests;

public sealed class TooltipTests
{
    private static BarModel Model(string widgets)
    {
        (TajConfig config, var diagnostics) = TajConfigLoader.Load($$"""
            bar {
                profile "default" {
                    height 32
                    inset 4
                    zone "left" { {{widgets}} }
                }
            }
            """);
        Assert.Empty(diagnostics);
        return new BarModel(config.Default);
    }

    private static VisualNode Arrange(BarModel model)
    {
        VisualNode tree = model.Build();
        new FlexLayout(new FixedTextMeasurer()).Arrange(tree, new Rect(0, 0, 1000, model.Profile.Height));
        return tree;
    }

    [Fact]
    public void ATruncatedReadoutCanExplainItselfWithoutLookingClickableOrGrowing()
    {
        using var model = Model("""
            text template="{{ window.title | truncate:5 }}" tooltip="{{ window.title }}"
            text "Next" on-click="layout --cycle"
            """);
        model.SetValue("window.title", "Read me in full & keep the ampersand");
        VisualNode tree = Arrange(model);
        VisualNode title = tree.Children[0].Children[0];
        VisualNode next = tree.Children[0].Children[1];
        Assert.Equal("Read…", title.Text);
        Assert.Equal(5 * FixedTextMeasurer.CharacterWidth + 12, title.Rect.Width);
        Assert.False(title.IsInteractive);
        var hit = BarModel.HoverAt(tree, title.Rect.CenterX, 1);
        Assert.Null(hit.Highlight);
        Assert.Equal("Read me in full & keep the ampersand", hit.Tooltip?.Tooltip);
        Assert.Same(next, BarModel.HoverAt(tree, next.Rect.CenterX, 1).Highlight);
        Assert.Null(BarModel.HoverAt(tree, next.Rect.CenterX, 1).Tooltip);
    }

    [Fact]
    public void AChildCanOverrideTheGroupTipWithoutTakingItsClickOrHighlight()
    {
        using var model = Model("""
            group id="player" padding=4 gap=8 on-click="media play-pause" tooltip="Play / pause" {
                text "Song" { tooltip "{{ track | upper }}" }
                text "Skip" on-click="media next"
            }
            """);
        VisualNode tree = Arrange(model);
        VisualNode group = tree.Children[0].Children[0];
        int x = group.Children[0].Rect.CenterX;
        Assert.Same(group, BarModel.HoverAt(tree, x, 15).Tooltip);

        // The track occurs only in the child's tooltip. No other source has changed.
        model.SetValue("track", "a new song");
        Assert.True(model.IsDirty);
        tree = Arrange(model);
        group = tree.Children[0].Children[0];
        var song = BarModel.HoverAt(tree, x, 31);
        Assert.Equal("A NEW SONG", song.Tooltip?.Tooltip);
        Assert.Same(group, song.Highlight);
        Assert.Equal("media play-pause", song.Highlight?.OnClick);
        var skip = BarModel.HoverAt(tree, group.Children[1].Rect.CenterX, 15);
        Assert.Equal("media next", skip.Highlight?.OnClick);
        Assert.Same(group, skip.Tooltip);
        Assert.Same(group, BarModel.HoverAt(tree, group.Children[0].Rect.Right + 2, 15).Tooltip);
    }

    [Fact]
    public void AllWidgetKindsCanCarryALiveTipIncludingTheFilledPartOfAMeter()
    {
        using var model = Model("""
            icon tooltip="Icon: {{ detail }}"
            layout tooltip="Layout: {{ detail }}"
            sparkline source="readings" tooltip="Graph: {{ detail }}"
            meter source="level" tooltip="Meter: {{ detail }}"
            spacer width=15 tooltip="Space: {{ detail }}"
            """);
        model.SetValue(FocusedWindow.IconKey, JsonSerializer.Serialize(
            new WindowIcon(1, 1, 1, "/////w==", "window"), IpcJsonContext.Default.WindowIcon));
        model.SetValue("layout", "splith");
        model.SetValue("readings", "1 2 3");
        model.SetValue("level", "90");
        model.SetValue("detail", "live");
        VisualNode tree = Arrange(model);
        var nodes = tree.Children[0].Children;
        Assert.Equal(["Icon: live", "Layout: live", "Graph: live", "Meter: live", "Space: live"],
            nodes.Select(n => BarModel.HoverAt(tree, n.Rect.CenterX, n.Rect.CenterY).Tooltip?.Tooltip));
        Assert.All(model.Profile.Zones[0].Widgets, w => Assert.Contains("detail", w.Dependencies));
        Assert.All(nodes, n => Assert.Null(n.HoverStyle));
        Assert.Same(nodes[3].Children[0], BarModel.HitTest(tree, nodes[3].Rect.CenterX, nodes[3].Rect.CenterY));
    }

    [Fact]
    public void EachWorkspaceDescribesTheHoveredEntryAndKeepsTheActiveWorkspaceSeparate()
    {
        using var model = Model("""
            workspaces hide-empty=#true tooltip="{{ workspace.label | upper }} ({{ workspace.name }}), active: {{ workspace }}"
            """);
        model.SetValue("workspace", "1");
        model.SetValue("workspaces", WorkspacesWidget.Encode([
            new("1", "Web", true, true), new("2", "Hidden", false, false), new("3", "Dev | Mail", false, true),
        ]));
        VisualNode tree = Arrange(model);
        VisualNode row = tree.Children[0].Children[0];
        Assert.Equal(["WEB (1), active: 1", "DEV | MAIL (3), active: 1"], row.Children.Select(c => c.Tooltip));
        var hit = BarModel.HoverAt(tree, row.Children[1].Rect.CenterX, 0);
        Assert.Same(row.Children[1], hit.Tooltip);
        Assert.Same(hit.Highlight, hit.Tooltip);
        Assert.NotNull(row.OnScrollDown);
    }

    [Fact]
    public void BlankAndHiddenWidgetsDoNotLeaveTooltipTargets()
    {
        using var model = Model("""
            text "{{ status }}" tooltip="This goes away"
            text "Readout" tooltip="{{ missing }}  "
            """);
        model.SetValue("status", "On");
        VisualNode before = Arrange(model);
        int x = before.Children[0].Children[0].Rect.CenterX;
        Assert.NotNull(BarModel.HoverAt(before, x, 1).Tooltip);
        model.SetValue("status", null);
        Assert.Null(BarModel.HoverAt(Arrange(model), x, 1).Tooltip);
    }

    [Fact]
    public void AProfileAndZoneProvideFallbacksAndFollowTheirOwnSources()
    {
        var (config, diagnostics) = TajConfigLoader.Load("""
            bar {
                profile "base" {
                    tooltip "{{ location }}"
                    zone "time" tooltip="{{ timezone }}" { text "12:00" }
                }
                profile "default" extends="base" {}
                profile "plain" { zone "time" { text "12:00" } }
            }
            """);
        Assert.Empty(diagnostics);
        using var model = new BarModel(config.Default);
        _ = Arrange(model);
        model.SetValue("location", "Screen 1");
        Assert.True(model.IsDirty);
        VisualNode bar = Arrange(model);
        Assert.Equal("Screen 1", BarModel.HoverAt(bar, 15, 10).Tooltip?.Tooltip);
        model.SetValue("timezone", "UTC");
        Assert.True(model.IsDirty);
        bar = Arrange(model);
        Assert.Equal("UTC", BarModel.HoverAt(bar, 15, 10).Tooltip?.Tooltip);
        Assert.Equal("Screen 1", BarModel.HoverAt(bar, 999, 10).Tooltip?.Tooltip);
        Assert.Null(BarModel.HoverAt(bar, 1000, 10).Tooltip);
        model.Profile = config.Profiles["plain"];
        Assert.Null(BarModel.HoverAt(Arrange(model), 15, 10).Tooltip);
        model.SetValue("timezone", "GMT");
        Assert.False(model.IsDirty);
    }

    [Fact]
    public void TooltipMistakesAreDiagnosedInsideGroups()
    {
        var (_, diagnostics) = TajConfigLoader.Load("""
            bar { profile "default" { zone "left" {
                group {
                    meter source="battery" tooltip="{{ context.typo }}"
                    text "Label" tooltip=#true
                    icon { tooltip }
                    layout tooltp="Cycle"
                }
            } } }
            """);
        Assert.Single(diagnostics, d => d.Code == "TAJ0021" && d.Message.Contains("context.typo", StringComparison.Ordinal));
        Assert.Equal(2, diagnostics.Count(d => d.Code == "TAJ0046"));
        Assert.Contains("tooltip", Assert.Single(diagnostics, d => d.Code == "TAJ0016").Hint!, StringComparison.Ordinal);
    }
}
