using Shubbak.Config;
using Shubbak.Core.Rendering;
using Shubbak.Ui.Layout;
using Taj.Core;

namespace Taj.Core.Tests;

/// <summary>
/// Gradients wherever a background goes - the bar, an island, a pill - and along a
/// bar's or an island's border.
/// </summary>
/// <remarks>
/// What is tested is that the config reaches the style the painter is given: the
/// gradient itself, the average that stands in for it where only one colour can be
/// drawn, and the hover derived from it. The pixels are the renderer's business and
/// are tested beside it.
/// </remarks>
public sealed class BarGradientTests
{
    private static readonly Gradient Glow = GradientOf("vertical #11111b #11111b #14363c");
    private static readonly Gradient Mint = GradientOf("#1dfb8d #00c2ff");

    private static Gradient GradientOf(string text)
    {
        Assert.True(Gradient.TryParse(text, out Gradient? gradient));
        return gradient!;
    }

    private static (TajConfig Config, IReadOnlyList<Diagnostic> Diagnostics) Load(string source) =>
        TajConfigLoader.Load(source);

    private static BarProfile Profile(string source, string name = "default")
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load(source);

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(diagnostics, d => d.Code == "TAJ0031");

        return config.Profiles[name];
    }

    private static VisualNode Build(BarProfile profile, Action<BarModel>? values = null)
    {
        using var model = new BarModel(profile);

        model.SetValue("workspaces", "1|One|1|1|1\t2|Two|1|1|0\t3|Three|0|1|0");
        model.SetValue("clock", "23:15");
        values?.Invoke(model);

        return model.Build();
    }

    private static VisualNode Find(VisualNode root, string id) =>
        root.SelfAndDescendants().Single(n => n.Id == id);

    private static string Bar(string profileBody) => $$"""
        bar {
            profile "default" {
                {{profileBody}}
            }
        }
        """;

    // ---- the bar -----------------------------------------------------------------

    [Fact]
    public void TheBarsBackgroundCanBeAGradient()
    {
        BarProfile profile = Profile(Bar("""background "vertical #11111b #11111b #14363c" """));

        Assert.Equal(Glow, profile.BackgroundGradient);
        Assert.Equal(Glow.Average, profile.Background);
        Assert.Equal(Glow, profile.SurfaceStyle.Gradient);
        Assert.Equal(Glow, Build(profile).Style.Gradient);
    }

    [Fact]
    public void TheBarsBorderCanBeAGradient()
    {
        // The hairline under a docked bar, fading out towards both ends.
        BarProfile profile = Profile(Bar("""border "#2dd4bf00 #2dd4bf #2dd4bf00" """));

        Gradient line = GradientOf("#2dd4bf00 #2dd4bf #2dd4bf00");
        VisualStyle surface = profile.SurfaceStyle;

        Assert.Equal(line, profile.BorderGradient);
        Assert.Equal(line, surface.BorderGradient);
        Assert.Equal(1, surface.BorderWidth);
        Assert.Equal(BorderSides.Bottom, surface.BorderSides);
    }

    [Fact]
    public void APlainBarHasNoGradient()
    {
        BarProfile profile = Profile(Bar("""background "#11111b" """));

        Assert.Null(profile.BackgroundGradient);
        Assert.Null(profile.BorderGradient);
        Assert.Null(profile.SurfaceStyle.Gradient);
        Assert.Null(TajConfigLoader.CreateDefault().Default.BackgroundGradient);
    }

    [Fact]
    public void AVariantInheritsAGradientUntilItWritesABackgroundOfItsOwn()
    {
        // What is written replaces what is inherited whole. A variant that writes a
        // colour and kept its parent's gradient would draw a gradient nobody wrote
        // for it, over the colour somebody did.
        const string Source = """
            bar {
                profile "default" {
                    background "vertical #11111b #11111b #14363c"
                    border "#2dd4bf00 #2dd4bf"
                }
                profile "same" extends="default" { height 30 }
                profile "solid" extends="default" {
                    background "#1e1e2e"
                    border "#ffffff14"
                }
                profile "own" extends="default" { background "#1dfb8d #00c2ff" }
            }
            """;

        BarProfile same = Profile(Source, "same");
        BarProfile solid = Profile(Source, "solid");
        BarProfile own = Profile(Source, "own");

        Assert.Equal(Glow, same.BackgroundGradient);
        Assert.NotNull(same.BorderGradient);

        Assert.Null(solid.BackgroundGradient);
        Assert.Equal(new Colour(0x1E, 0x1E, 0x2E), solid.Background);
        Assert.Null(solid.BorderGradient);

        Assert.Equal(Mint, own.BackgroundGradient);
        Assert.NotNull(own.BorderGradient);
    }

    // ---- islands and pills -------------------------------------------------------

    [Fact]
    public void AnIslandCanBeAGradient()
    {
        BarProfile profile = Profile(Bar("""
            zone "right" justify="end" background="#1dfb8d #00c2ff" border="#ffffff00 #ffffff40" radius=6 {
                text id="clock" template="{{ clock }}"
            }
            """));

        BarZone zone = profile.Zones.Single();
        VisualNode right = Find(Build(profile), "right");

        Assert.True(zone.IsIsland);
        Assert.Equal(Mint, right.Style.Gradient);
        Assert.Equal(GradientOf("#ffffff00 #ffffff40"), right.Style.BorderGradient);
        Assert.Equal(1, right.Style.BorderWidth);
    }

    [Fact]
    public void AWidgetsPillCanBeAGradient()
    {
        BarProfile profile = Profile(Bar("""
            zone "right" justify="end" {
                text id="clock" template="{{ clock }}" background="#1dfb8d #00c2ff" radius=5
            }
            """));

        VisualNode clock = Find(Build(profile), "clock");

        Assert.Equal(Mint, clock.Style.Gradient);
        Assert.Equal(Mint.Average, clock.Style.Background);
    }

    [Fact]
    public void TheWorkspacePillsCanBeGradients()
    {
        BarProfile profile = Profile(Bar("""
            zone "left" justify="start" {
                workspaces focused-background="#1dfb8d #00c2ff" active-background="vertical #11111b #11111b #14363c" focused-colour="#11111b"
            }
            """));

        VisualNode tree = Build(profile);

        // One is focused, two is on screen elsewhere, three is merely occupied.
        Assert.Equal(Mint, Find(tree, "workspaces.1").Style.Gradient);
        Assert.Equal(Glow, Find(tree, "workspaces.2").Style.Gradient);
        Assert.Null(Find(tree, "workspaces.3").Style.Gradient);
    }

    [Fact]
    public void HoveringAFocusedGradientPillKeepsItsGradientUnlessTheHoverSaysOtherwise()
    {
        VisualNode kept = Find(Build(Profile(Bar("""
            zone "left" justify="start" { workspaces focused-background="#1dfb8d #00c2ff" hover-background="#00000000" }
            """))), "workspaces.1");

        VisualNode replaced = Find(Build(Profile(Bar("""
            zone "left" justify="start" { workspaces focused-background="#1dfb8d #00c2ff" hover-background="#ffffff1a" }
            """))), "workspaces.1");

        Assert.Equal(Mint, kept.HoverStyle!.Value.Gradient);
        Assert.Null(replaced.HoverStyle!.Value.Gradient);
        Assert.Equal(new Colour(0xFF, 0xFF, 0xFF, 0x1A), replaced.HoverStyle!.Value.Background);
    }

    [Fact]
    public void HoveringAGradientPillLightensTheGradient()
    {
        // A hover that lightened only the colour standing in for the gradient left the
        // gradient as it was, and the pill did not change under the pointer at all.
        VisualNode clock = Find(Build(Profile(Bar("""
            zone "right" justify="end" {
                text id="clock" template="{{ clock }}" background="#1dfb8d #00c2ff" on-click="exec clock"
            }
            """))), "clock");

        Assert.Equal(Mint.Lerp(Colour.White, 0.2), clock.HoverStyle!.Value.Gradient);
    }

    [Fact]
    public void AHoverBackgroundReplacesTheGradientAndMayBeOne()
    {
        VisualNode solid = Find(Build(Profile(Bar("""
            zone "right" justify="end" {
                text id="clock" template="{{ clock }}" background="#1dfb8d #00c2ff" hover-background="#ffffff33" on-click="exec clock"
            }
            """))), "clock");

        VisualNode graded = Find(Build(Profile(Bar("""
            zone "right" justify="end" {
                text id="clock" template="{{ clock }}" background="#1dfb8d" hover-background="#1dfb8d #00c2ff" on-click="exec clock"
            }
            """))), "clock");

        Assert.Null(solid.HoverStyle!.Value.Gradient);
        Assert.Equal(new Colour(0xFF, 0xFF, 0xFF, 0x33), solid.HoverStyle!.Value.Background);

        Assert.Equal(Mint, graded.HoverStyle!.Value.Gradient);
    }

    [Fact]
    public void AnIconsHoverCanBeAGradient()
    {
        // The four widgets that share one hover rule read their hover the same way.
        BarProfile profile = Profile(Bar("""
            zone "right" justify="end" {
                layout id="layout" source="layout" hover-background="#1dfb8d #00c2ff" on-click="layout --cycle"
            }
            """));

        VisualNode layout = Find(Build(profile, m => m.SetValue("layout", "fibonacci")), "layout");

        Assert.Equal(Mint, layout.HoverStyle!.Value.Gradient);
    }

    [Fact]
    public void AWhenBlockRestatesTheBackgroundWhole()
    {
        BarProfile profile = Profile(Bar("""
            zone "right" justify="end" {
                text id="mode" template="{{ binding_mode }}" background="#1dfb8d #00c2ff" {
                    when value="resize" background="#f38ba8"
                    when value="launch" background="vertical #11111b #11111b #14363c"
                }
            }
            """));

        VisualNode resize = Find(Build(profile, m => m.SetValue("binding_mode", "resize")), "mode");
        VisualNode launch = Find(Build(profile, m => m.SetValue("binding_mode", "launch")), "mode");
        VisualNode other = Find(Build(profile, m => m.SetValue("binding_mode", "other")), "mode");

        Assert.Null(resize.Style.Gradient);
        Assert.Equal(new Colour(0xF3, 0x8B, 0xA8), resize.Style.Background);
        Assert.Equal(Glow, launch.Style.Gradient);
        Assert.Equal(Mint, other.Style.Gradient);
    }

    [Fact]
    public void AMetersTrackCanBeAGradientAndIsFaintWithoutOne()
    {
        BarProfile profile = Profile(Bar("""
            zone "right" justify="end" {
                meter id="graded" source="battery" background="#ffffff1a #ffffff40"
                meter id="plain" source="battery"
            }
            """));

        VisualNode tree = Build(profile, m => m.SetValue("battery", "50"));

        Assert.Equal(GradientOf("#ffffff1a #ffffff40"), Find(tree, "graded").Style.Gradient);
        Assert.Null(Find(tree, "plain").Style.Gradient);
        Assert.Equal(new Colour(0xFF, 0xFF, 0xFF, 0x1A), Find(tree, "plain").Style.Background);
    }

    // ---- what is pointed out -----------------------------------------------------

    [Fact]
    public void AGradientIsNotMistakenForABadColourWhereOneIsDrawn()
    {
        (_, IReadOnlyList<Diagnostic> diagnostics) = Load("""
            bar {
                profile "default" {
                    background "vertical #11111b #14363c"
                    border "#2dd4bf00 #2dd4bf #2dd4bf00"
                    zone "left" justify="start" background="#ffffff0d #ffffff1a" border="#ffffff00 #ffffff40" {
                        workspaces focused-background="#1dfb8d #00c2ff" active-background="#8dbcff40 #8dbcff1a" hover-background="#ffffff1a #ffffff33"
                    }
                    zone "right" justify="end" {
                        text template="{{ clock }}" background="#1dfb8d #00c2ff" hover-background="#ffffff1a #ffffff33" on-click="exec clock" {
                            when value="00:00" background="#f38ba8 #fab387"
                        }
                    }
                }
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ABrokenGradientIsReportedWithHowToWriteOne()
    {
        (TajConfig config, IReadOnlyList<Diagnostic> diagnostics) = Load(Bar("""background "vertical #11111b #12345" """));

        Diagnostic warning = Assert.Single(diagnostics, d => d.Code == "TAJ0031");

        Assert.Contains("vertical #11111b #12345", warning.Message, StringComparison.Ordinal);
        Assert.Contains("gradient", warning.Hint!, StringComparison.Ordinal);
        Assert.Null(config.Profiles["default"].BackgroundGradient);
    }

    [Fact]
    public void AGradientWhereNothingWouldDrawItIsReported()
    {
        // Text is drawn in one colour. A gradient written as one parses as nothing and
        // falls back without a word, unless it is pointed out.
        (_, IReadOnlyList<Diagnostic> diagnostics) = Load(Bar("""
            zone "right" justify="end" {
                text template="{{ clock }}" colour="#1dfb8d #00c2ff"
            }
            """));

        Diagnostic warning = Assert.Single(diagnostics, d => d.Code == "TAJ0031");

        Assert.Contains("'colour'", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("gradient", warning.Hint!, StringComparison.Ordinal);
    }
}
