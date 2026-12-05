namespace Shubbak.Config.Tests;

public sealed class RuleFragmentTests
{
    [Theory]
    [InlineData("rule one { match { class Foo; }; do { float; }; }\nrule dropped { match { class Bar; }; }")]
    [InlineData("rules { rule one { match { class Foo; }; do { float; }; }; }\nrule two { match { class Bar; }; do { tile; }; }")]
    public void NeitherPreviewNorAddAcceptsAPartialBatch(string fragment)
    {
        _ = ConfigLoader.ReadRuleFragment(fragment, ShubbakConfig.Default.Apps, out _, out var refusal);
        Assert.NotNull(refusal);
        Assert.False(ConfigEditor.PlanAddition("", fragment, false, null).Accepted);
    }
}
