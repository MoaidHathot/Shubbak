using System.Text.Json;
using Dalil.Core;
using Shubbak.Ipc;

namespace Dalil.Tests;

public sealed class InspectionRowsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChoosingAReportUsesAReadOnlyMethodAndLeavesItsAnswerReadable(bool shortcut)
    {
        const string rule = "rule sample { match { class Foo; }; do { close; }; }";
        PaletteEntry entry = shortcut ? Assert.Single(PaletteEntries.TypedShortcut("key alt+f9")) :
            Assert.Single(PaletteActions.AsEntries(PaletteActions.ForRule(rule)), e => e.Inspection.Kind == InspectionKind.Rule);
        Assert.Equal(PaletteChoice.ReadInspection, PaletteInput.Choose(entry, PaletteMode.Help, !shortcut));
        string pipe = $"shubbak-test-{Guid.NewGuid():N}";
        await using var server = new IpcServer { PipeName = pipe };
        server.Start(request =>
        {
            Assert.Equal(shortcut ? "explain-key" : "preview-rule", request.Method);
            Assert.Equal(shortcut ? "alt+f9" : rule, request.Payload);
            return Task.FromResult(new IpcResponse(request.Id, true, JsonSerializer.Serialize(
                new InspectionReport([new("Result", "one answer")]), IpcJsonContext.Default.InspectionReport)));
        });
        await using var connection = new WmConnection { PipeName = pipe };
        var row = Assert.Single(await connection.InspectRowsAsync(entry.Inspection).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Result: one answer", row.Expands);
        Assert.Empty(row.Command);
    }

    [Fact]
    public void EnterOnAConfiguredBindingExplainsItRatherThanRunningIt()
    {
        var row = Assert.Single(PaletteEntries.ForHelp([new BindingInfo("alt+q", null, ["close"], false)]), e => e.Primary == "alt+q");
        Assert.Equal(PaletteChoice.ReadInspection, PaletteInput.Choose(row, PaletteMode.Help, false));
        Assert.Equal("alt+q", row.Inspection.Text);
        Assert.Empty(row.Command);
    }

    [Fact]
    public void TheNamedUndoRowTargetsTheDisplayedEdit()
    {
        var edit = Guid.NewGuid();
        var status = WmStatus.Unknown with { UndoDescription = "Undo resize on workspace 2", UndoRevision = edit };
        var row = Assert.Single(PaletteEntries.ForCommands([new("undo-layout", "Undo", [], [])], status));
        Assert.Equal("Undo resize on workspace 2", row.Secondary);
        Assert.Equal($"undo-layout --if-edit {edit:N}", row.Command);
    }
}
