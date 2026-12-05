using Shubbak.Config;

namespace Shubbak.Wm.Tests;

public sealed class RulePreviewTests
{
    [Fact]
    public void ShowsCollateralMatchesUsingTheLoadedAppPathAndCurrentTitleWithoutRunningActions()
    {
        var apps = ConfigLoader.Load("""
            app "teams" { path ends-with="Teams.exe"; class "TeamsClass"; }
            """).Config.Apps;
        var rules = ConfigLoader.ReadRuleFragment("""
            rule "float calls" on="focus" { match { app "teams"; !title contains="settings"; }; do { float; }; }
            rule "on rename" on="title-change" { match { title equals="nobody"; }; do { close; }; }
            """, apps, out var diagnostics, out var refusal);
        Assert.Null(refusal);
        var report = RulePreview.Match(rules, apps,
        [
            new(1, "2", new("Call", "TeamsClass", "teams", @"C:\Teams.exe")),
            new(2, null, new("Main window", "TeamsClass", "teams", @"C:\Teams.exe")),
            new(3, "2", new("Settings", "TeamsClass", "teams", @"C:\Teams.exe")),
            new(4, null, new("Lookalike", "TeamsClass", "teams", null)),
        ], diagnostics)!;
        Assert.Contains(report.Lines, l => l.Label == "float calls" && l.Value.Contains("2 matches") && l.Value.Contains("on focus"));
        Assert.Contains(report.Lines, l => l.Label == "0x2" && l.Value.Contains("Main window") && l.Value.Contains("unmanaged"));
        Assert.DoesNotContain(report.Lines, l => l.Label is "0x3" or "0x4");
        Assert.Contains(report.Lines, l => l.Label == "on rename" && l.Value.Contains("0 matches"));
    }

    [Theory]
    [InlineData("general { startup-command shubbak; }")]
    [InlineData("rule {")]
    [InlineData("rule { match { app missing; }; do { close; }; }")]
    [InlineData("rules { rule { do { close; }; }; }")]
    public void MalformedOrUnrelatedFragmentsAreRefused(string fragment)
    {
        _ = ConfigLoader.ReadRuleFragment(fragment, ShubbakConfig.Default.Apps, out _, out var refusal);
        Assert.NotNull(refusal);
    }

    [Fact]
    public void LimitsRowsButCountsEveryMatch()
    {
        var apps = ShubbakConfig.Default.Apps;
        var rules = ConfigLoader.ReadRuleFragment("rules { rule all { match { class Foo; }; do { manage; }; }; }", apps, out var diagnostics, out var refusal);
        Assert.Null(refusal);
        var windows = Enumerable.Range(1, 200).Select(i => new RulePreview.Window(i, "ws", new("one", "Foo", "test", null))).ToArray();
        var report = RulePreview.Match(rules, apps, windows, diagnostics)!;
        Assert.Equal(52, report.Lines.Count);
        Assert.Contains("200 matches (first 50 shown)", report.Lines[1].Value, StringComparison.Ordinal);
    }
}
