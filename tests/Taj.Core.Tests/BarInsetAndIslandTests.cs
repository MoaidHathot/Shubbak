using Shubbak.Config;
using Shubbak.Core.Geometry;
using Shubbak.Core.Rendering;
using Shubbak.Ui.Layout;
using Taj.Core;

namespace Taj.Core.Tests;

/// <summary>
/// The two settings that let a pill float inside the bar: a profile's <c>inset</c>,
/// the room above and below the widgets, and a zone's island - one pill behind a group
/// of widgets rather than one behind each.
/// </summary>
public sealed class BarInsetAndIslandTests
{
    private static readonly Colour Faint = new(0xFF, 0xFF, 0xFF, 0x14);

    private static (TajConfig Config, IReadOnlyList<Diagnostic> Diagnostics) Load(string source) =>
        TajConfigLoader.Load(source);

    private static BarProfile Profile(string source, string name = "default")
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load(source);

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        return config.Profiles[name];
    }

    private static VisualNode Build(BarProfile profile, Action<BarModel>? values = null)
    {
        using var model = new BarModel(profile);

        model.SetValue("workspaces", "1|One|1|1|1\t2|Two|0|1|0");
        model.SetValue("clock", "23:15");
        values?.Invoke(model);

        return model.Build();
    }

    private static VisualNode Arrange(BarProfile profile, Action<BarModel>? values = null)
    {
        VisualNode tree = Build(profile, values);

        new FlexLayout(new FixedTextMeasurer()).Arrange(tree, new Rect(0, 0, 400, profile.Height));

        return tree;
    }

    private static VisualNode Find(VisualNode root, string id) =>
        root.SelfAndDescendants().Single(n => n.Id == id);

    // ---- inset -------------------------------------------------------------------

    [Fact]
    public void TheInsetIsRoomAboveAndBelowTheWidgets()
    {
        BarProfile profile = Profile("""
            bar {
                profile "default" {
                    height 30
                    padding 7
                    inset 5
                }
            }
            """);

        Assert.Equal(new Edges(7, 5, 7, 5), profile.Padding);
    }

    [Fact]
    public void ThereIsNoInsetUnlessAsked()
    {
        // Widgets running from edge to edge is the bar there always was.
        BarProfile profile = Profile("""
            bar {
                profile "default" {
                    height 30
                    padding 7
                }
            }
            """);

        Assert.Equal(new Edges(7, 0, 7, 0), profile.Padding);
        Assert.Equal(0, TajConfigLoader.CreateDefault().Default.Padding.Vertical);
    }

    [Fact]
    public void TheInsetCanBeWrittenAsAProperty()
    {
        Assert.Equal(4, Profile("""
            bar {
                profile "default" inset=4 { height 30 }
            }
            """).Padding.Top);
    }

    [Fact]
    public void AVariantInheritsTheInsetAndCanTakeItAway()
    {
        const string Source = """
            bar {
                profile "default" {
                    height 30
                    inset 5
                }
                profile "slim" extends="default" {
                    height 26
                }
                profile "flat" extends="default" {
                    inset 0
                }
            }
            """;

        Assert.Equal(5, Profile(Source, "slim").Padding.Top);
        Assert.Equal(5, Profile(Source, "slim").Padding.Bottom);
        Assert.Equal(0, Profile(Source, "flat").Padding.Vertical);
    }

    [Fact]
    public void AnInsetThatLeavesNoRoomIsReportedAndDropped()
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    height 20
                    inset 10
                }
            }
            """);

        Diagnostic warning = Assert.Single(diagnostics, d => d.Code == "TAJ0043");

        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("10", warning.Message, StringComparison.Ordinal);
        Assert.Contains("inset 3", warning.Hint!, StringComparison.Ordinal);
        Assert.Equal(0, config.Profiles["default"].Padding.Vertical);
    }

    [Fact]
    public void ANegativeInsetIsReported()
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    height 30
                    inset -2
                }
            }
            """);

        Assert.Single(diagnostics, d => d.Code == "TAJ0025");
        Assert.Equal(0, config.Profiles["default"].Padding.Vertical);
    }

    [Fact]
    public void WidgetsAreLaidOutInTheBandBetweenTheInset()
    {
        VisualNode tree = Arrange(Profile("""
            bar {
                profile "default" {
                    height 30
                    inset 5
                    zone "left" justify="start" { workspaces }
                    zone "right" justify="end" grow=1 { text id="clock" template="{{ clock }}" }
                }
            }
            """));

        foreach (string id in new[] { "workspaces.1", "workspaces.2", "clock" })
        {
            VisualNode node = Find(tree, id);

            Assert.Equal(5, node.Rect.Top);
            Assert.Equal(20, node.Rect.Height);
        }
    }

    [Fact]
    public void APointInTheInsetLandsOnTheWidgetItIsOver()
    {
        // The room is there to be looked at. Without this it was a strip along both
        // edges of the bar where a workspace could not be clicked or scrolled.
        VisualNode tree = Arrange(Profile("""
            bar {
                profile "default" {
                    height 30
                    inset 5
                    zone "left" justify="start" { workspaces }
                }
            }
            """));

        VisualNode one = Find(tree, "workspaces.1");
        int x = one.Rect.Left + 1;

        Assert.Same(tree, tree.HitTest(x, 1));
        Assert.Same(one, BarModel.HitTest(tree, x, 1));
        Assert.Same(one, BarModel.HitTest(tree, x, 29));
        Assert.Same(one, BarModel.HitTest(tree, x, 15));
        Assert.Null(BarModel.HitTest(tree, x, 30));
    }

    // ---- islands -------------------------------------------------------------------

    private const string Island = """
        bar {
            profile "default" {
                height 30
                zone "left" justify="start" grow=1 { workspaces }
                zone "right" justify="end" background="#ffffff14" radius=6 padding=8 border="#ffffff1f" gap=4 {
                    text id="mode" template="{{ binding_mode }}"
                    text id="clock" template="{{ clock }}"
                }
            }
        }
        """;

    [Fact]
    public void AZoneWithABackgroundIsAnIsland()
    {
        BarProfile profile = Profile(Island);
        VisualNode right = Find(Build(profile), "right");

        Assert.True(profile.Zones.Single(z => z.Id == "right").IsIsland);
        Assert.Equal(Faint, right.Style.Background);
        Assert.Equal(6, right.Style.CornerRadius);
        Assert.Equal(1, right.Style.BorderWidth);
        Assert.Equal(new Colour(0xFF, 0xFF, 0xFF, 0x1F), right.Style.BorderColour);
        Assert.Equal(BorderSides.All, right.Style.BorderSides);
        Assert.Equal(new Edges(8, 0, 8, 0), right.Box.Padding);
    }

    [Fact]
    public void AnIslandsWidgetsSitInsideItsPadding()
    {
        VisualNode tree = Arrange(Profile(Island));
        VisualNode right = Find(tree, "right");
        VisualNode clock = Find(tree, "clock");

        Assert.Equal(right.Rect.Right - 8, clock.Rect.Right);
    }

    [Fact]
    public void AnIslandWithNothingShowingDrawsNothing()
    {
        // An empty pill where the readouts were would look like a rendering fault -
        // the reason a hidden widget leaves no box behind either.
        BarProfile profile = Profile("""
            bar {
                profile "default" {
                    zone "right" justify="end" background="#ffffff14" radius=6 padding=8 {
                        text id="mode" template="{{ binding_mode }}"
                    }
                }
            }
            """);

        VisualNode quiet = Find(Build(profile), "right");
        VisualNode loud = Find(Build(profile, m => m.SetValue("binding_mode", "resize")), "right");

        Assert.True(quiet.Style.Background.IsTransparent);
        Assert.Equal(Edges.Zero, quiet.Box.Padding);
        Assert.True(quiet.Visible);

        Assert.Equal(Faint, loud.Style.Background);
        Assert.Equal(new Edges(8, 0, 8, 0), loud.Box.Padding);
    }

    [Fact]
    public void AZoneIsNotAnIslandUnlessAsked()
    {
        BarProfile profile = Profile("""
            bar {
                profile "default" {
                    zone "right" justify="end" { text id="clock" template="{{ clock }}" }
                }
            }
            """);

        VisualNode right = Find(Build(profile), "right");

        Assert.False(profile.Zones.Single().IsIsland);
        Assert.True(right.Style.Background.IsTransparent);
        Assert.Equal(0, right.Style.BorderWidth);
        Assert.Equal(Edges.Zero, right.Box.Padding);
    }

    [Fact]
    public void AnIslandsPillFillsTheBandBetweenTheInset()
    {
        // The two together: the island floats, and the widgets in it sit on the same
        // band its pill does.
        VisualNode tree = Arrange(Profile("""
            bar {
                profile "default" {
                    height 30
                    padding 0
                    inset 4
                    zone "right" justify="end" grow=1 background="#ffffff14" radius=6 {
                        text id="clock" template="{{ clock }}"
                    }
                }
            }
            """));

        Assert.Equal(new Rect(0, 4, 400, 22), Find(tree, "right").Rect);
        Assert.Equal(4, Find(tree, "clock").Rect.Top);
    }

    [Fact]
    public void TheNewKeysAreNotMistakenForTypos()
    {
        (_, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    height 30
                    inset 3
                    zone "right" justify="end" background="#ffffff14" radius=6 padding=8 border="#ffffff1f" {
                        text template="{{ clock }}"
                    }
                }
            }
            """);

        Assert.DoesNotContain(diagnostics, d => d.Code is "TAJ0014" or "TAJ0015");
    }

    [Fact]
    public void ABadIslandColourIsReported()
    {
        (_, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    zone "right" justify="end" background="#12345" {
                        text template="{{ clock }}"
                    }
                }
            }
            """);

        Diagnostic warning = Assert.Single(diagnostics, d => d.Code == "TAJ0031");

        Assert.Contains("zone 'right'", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANonsensicalIslandMeasureIsReported()
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    zone "right" justify="end" background="#ffffff14" radius=-3 padding="wide" {
                        text template="{{ clock }}"
                    }
                }
            }
            """);

        Assert.Equal(2, diagnostics.Count(d => d.Code == "TAJ0025"));

        BarZone zone = config.Profiles["default"].Zones.Single();

        Assert.Equal(0, zone.Style.CornerRadius);
        Assert.Equal(0, zone.Padding);
    }
}
