using Shubbak.Config;
using Shubbak.Core.Geometry;
using Shubbak.Core.Rendering;
using Shubbak.Ui.Layout;
using Taj.Core;
using Taj.Core.Widgets;

namespace Taj.Core.Tests;

/// <summary>
/// A group: several widgets drawn as one pill, with one hover and one click - a
/// session's logo and its name, tinted together by what the session is doing.
/// </summary>
public sealed class GroupWidgetTests
{
    private static readonly Colour Neutral = new(0xFF, 0xFF, 0xFF, 0x12);
    private static readonly Colour Working = new(0x8D, 0xBC, 0xFF, 0x29);
    private static readonly Colour Waiting = new(0xF9, 0xE2, 0xAF, 0x40);

    private const string Session = """
        bar {
            profile "default" {
                height 30
                padding 0
                inset 4
                zone "agents" justify="start" {
                    group id="agent" background="#ffffff12" radius=6 padding=2 gap=1 on-click="signal agents focus 1" {
                        icon source="agent.icon" size=16
                        text id="agent-name" template="{{ agent.name }}" colour="#cdd6f4b3" {
                            when of="agent.state" value="blocked" colour="#f9e2af" bold=#true
                        }
                        when of="agent.state" value="working" background="#8dbcff29"
                        when of="agent.state" value="blocked" background="#f9e2af40"
                    }
                }
            }
        }
        """;

    private static (TajConfig Config, IReadOnlyList<Diagnostic> Diagnostics) Load(string source) =>
        TajConfigLoader.Load(source);

    private static BarProfile Profile(string source)
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load(source);

        Assert.Empty(diagnostics);

        return config.Profiles["default"];
    }

    private static VisualNode Build(BarProfile profile, params (string Key, string Value)[] values)
    {
        using var model = new BarModel(profile);

        foreach ((string key, string value) in values) model.SetValue(key, value);

        return model.Build();
    }

    private static VisualNode Find(VisualNode root, string id) =>
        root.SelfAndDescendants().Single(n => n.Id == id);

    [Fact]
    public void AGroupIsOnePillAroundItsWidgets()
    {
        VisualNode group = Find(Build(Profile(Session), ("agent.name", "Shubbak")), "agent");

        Assert.Equal(VisualKind.Container, group.Kind);
        Assert.Equal(FlexDirection.Row, group.Direction);
        Assert.Equal(AlignItems.Stretch, group.Align);
        Assert.Equal(1, group.Gap);
        Assert.Equal(Neutral, group.Style.Background);
        Assert.Equal(6, group.Style.CornerRadius);
        Assert.Equal(new Edges(2, 0, 2, 0), group.Box.Padding);
        Assert.Equal(["icon", "agent-name"], group.Children.Select(c => c.Id));
    }

    [Fact]
    public void AGroupWithNothingShowingIsHidden()
    {
        // As a widget with nothing to say leaves no box, a session that has gone leaves
        // no empty pill where it was.
        BarProfile profile = Profile(Session);

        Assert.False(Find(Build(profile), "agent").Visible);
        Assert.True(Find(Build(profile, ("agent.name", "Shubbak")), "agent").Visible);
    }

    [Fact]
    public void AGroupIsTintedByTheSourceItNames()
    {
        BarProfile profile = Profile(Session);

        VisualNode idle = Find(Build(profile, ("agent.name", "Shubbak"), ("agent.state", "idle")), "agent");
        VisualNode working = Find(Build(profile, ("agent.name", "Shubbak"), ("agent.state", "working")), "agent");
        VisualNode blocked = Find(Build(profile, ("agent.name", "Shubbak"), ("agent.state", "blocked")), "agent");

        Assert.Equal(Neutral, idle.Style.Background);
        Assert.Equal(Working, working.Style.Background);
        Assert.Equal(Waiting, blocked.Style.Background);
    }

    [Fact]
    public void TheWidgetsInsideKeepTheirOwnConditions()
    {
        // The name changes colour while the pill behind it changes tint.
        VisualNode name = Find(Build(Profile(Session), ("agent.name", "Shubbak"), ("agent.state", "blocked")), "agent-name");

        Assert.Equal(new Colour(0xF9, 0xE2, 0xAF), name.Style.Foreground);
        Assert.True(name.Style.Font.Bold);
    }

    [Fact]
    public void TheWidgetsInsideTakeTheGroupsColourAndFontUnlessTheySayOtherwise()
    {
        BarProfile profile = Profile("""
            bar {
                profile "default" {
                    zone "right" justify="end" {
                        group id="time" colour="#8dbcff" font="Cascadia Code" font-size=11 {
                            text id="date" template="{{ date }}"
                            text id="clock" template="{{ clock }}" colour="#ffffff" font-size=13
                        }
                    }
                }
            }
            """);

        VisualNode tree = Build(profile, ("date", "Tue 15 Dec"), ("clock", "02:58"));
        VisualNode date = Find(tree, "date");
        VisualNode clock = Find(tree, "clock");

        Assert.Equal(new Colour(0x8D, 0xBC, 0xFF), date.Style.Foreground);
        Assert.Equal("Cascadia Code", date.Style.Font.Family);
        Assert.Equal(11, date.Style.Font.Size);

        Assert.Equal(Colour.White, clock.Style.Foreground);
        Assert.Equal("Cascadia Code", clock.Style.Font.Family);
        Assert.Equal(13, clock.Style.Font.Size);
    }

    [Fact]
    public void TheGroupIsTheControlAndItsWidgetsAreNot()
    {
        // One hover for the whole pill, and a click anywhere on it is the group's: the
        // bar walks up from what was hit to the nearest node with a command.
        VisualNode tree = Build(Profile(Session), ("agent.name", "Shubbak"), ("agent.state", "working"));
        VisualNode group = Find(tree, "agent");

        Assert.Equal("signal agents focus 1", group.OnClick);
        Assert.Equal(Working.Lerp(Colour.White, 0.2), group.HoverStyle!.Value.Background);
        Assert.All(group.Children, child => Assert.Null(child.HoverStyle));
        Assert.All(group.Children, child => Assert.Null(child.OnClick));
    }

    [Fact]
    public void APointOnTheGroupLandsInsideIt()
    {
        BarProfile profile = Profile(Session);
        VisualNode tree = Build(profile, ("agent.name", "Shubbak"));

        new FlexLayout(new FixedTextMeasurer()).Arrange(tree, new Rect(0, 0, 400, profile.Height));

        VisualNode group = Find(tree, "agent");
        VisualNode name = Find(tree, "agent-name");

        Assert.Equal(new Rect(0, 4, group.Rect.Width, 22), group.Rect);
        Assert.Same(name, BarModel.HitTest(tree, name.Rect.Left + 2, 1));
        Assert.Contains(name, group.Children);
    }

    [Fact]
    public void AGroupRebuildsForWhatItsWidgetsReadAndWhatItTests()
    {
        GroupWidget group = Assert.IsType<GroupWidget>(Profile(Session).Zones.Single().Widgets.Single());

        Assert.Equal(["agent.icon", "agent.name", "agent.state"], group.Dependencies.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ATextsPaddingIsSixUnlessSaid()
    {
        // Inside a group the picture beside a name already has room of its own, and the
        // gap between a logo and its name was twice the pill's edge.
        BarProfile profile = Profile("""
            bar {
                profile "default" {
                    zone "right" justify="end" {
                        text id="plain" template="{{ clock }}"
                        text id="tight" template="{{ clock }}" padding=3
                    }
                }
            }
            """);

        VisualNode tree = Build(profile, ("clock", "03:06"));

        Assert.Equal(Edges.Symmetric(6, 0), Find(tree, "plain").Box.Padding);
        Assert.Equal(Edges.Symmetric(3, 0), Find(tree, "tight").Box.Padding);
    }

    [Fact]
    public void ANegativeTextPaddingIsReportedAndLeftAtSix()
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    zone "right" justify="end" {
                        text id="clock" template="{{ clock }}" padding=-2
                    }
                }
            }
            """);

        Assert.Single(diagnostics, d => d.Code == "TAJ0025");
        Assert.Equal(Edges.Symmetric(6, 0), Find(Build(config.Profiles["default"], ("clock", "03:06")), "clock").Box.Padding);
    }

    [Fact]
    public void AnEmptyGroupIsReported()
    {
        (_, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    zone "right" justify="end" {
                        group id="nothing" background="#ffffff12" { }
                    }
                }
            }
            """);

        Diagnostic warning = Assert.Single(diagnostics, d => d.Code == "TAJ0044");

        Assert.Contains("nothing", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AConditionThatNamesNoSourceIsReportedAndIgnored()
    {
        // `when not="x"` with nothing to compare against would hold for ever.
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    zone "right" justify="end" {
                        group id="g" {
                            text template="{{ clock }}"
                            when not="x" background="#f38ba8"
                        }
                    }
                }
            }
            """);

        Assert.Single(diagnostics, d => d.Code == "TAJ0045");

        GroupWidget group = Assert.IsType<GroupWidget>(config.Profiles["default"].Zones.Single().Widgets.Single());

        Assert.Empty(group.Conditions);
    }

    [Fact]
    public void AMistakeInsideAGroupIsStillPointedOut()
    {
        (_, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    zone "right" justify="end" {
                        group id="g" {
                            text template="{{ clock }}" colur="#ffffff"
                            text template="{{ context.nope }}"
                        }
                    }
                }
            }
            """);

        Assert.Contains(diagnostics, d => d.Code == "TAJ0016" && d.Message.Contains("colur", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Code == "TAJ0021" && d.Message.Contains("nope", StringComparison.Ordinal));
    }

    [Fact]
    public void AGroupsOwnConditionsAreCheckedForUndeclaredContexts()
    {
        (_, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    zone "right" justify="end" {
                        group id="g" {
                            text template="{{ clock }}"
                            when of="context.nope" value="nope" background="#f38ba8"
                        }
                    }
                }
            }
            """);

        Assert.Single(diagnostics, d => d.Code == "TAJ0021");
    }

    [Fact]
    public void ASparklineInsideAGroupStillFollowsItsHistory()
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                source "cpu" kind="command" command="cpu.exe" interval=1000 history=30

                profile "default" {
                    zone "right" justify="end" {
                        group id="g" {
                            text template="{{ cpu }}%"
                            sparkline id="graph" source="cpu.history"
                        }
                        group id="h" {
                            sparkline id="wrong" source="cpu"
                        }
                    }
                }
            }
            """);

        GroupWidget group = (GroupWidget)config.Profiles["default"].Zones.Single().Widgets[0];
        SparklineWidget graph = group.Children.OfType<SparklineWidget>().Single();

        Assert.Equal(30, graph.Points);
        Assert.Single(diagnostics, d => d.Code == "TAJ0039");
    }
}
