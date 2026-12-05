using System.Diagnostics;
using System.Text.Json;
using Shubbak.Config;
using Shubbak.Core.Commands;
using Shubbak.Ipc;
using Shubbak.Native;

namespace Shubbak.Wm;

internal sealed partial class WmDaemonIpc
{
    private int _previewInFlight;

    private async Task<IpcResponse> PreviewRuleAsync(IpcRequest request)
    {
        if (request.Payload is not { Length: > 0 and <= 65536 } kdl)
            return new(request.Id, false, null, "Supply up to 64 Ki characters of rule KDL.");
        if (Interlocked.CompareExchange(ref _previewInFlight, 1, 0) != 0)
            return new(request.Id, false, null, "Another rule preview is in progress; try again in a moment.");
        try { return await ReadPreviewAsync(request.Id, kdl).ConfigureAwait(false); }
        finally { Volatile.Write(ref _previewInFlight, 0); }
    }

    private async Task<IpcResponse> ReadPreviewAsync(int id, string kdl)
    {
        // Only immutable app definitions and workspace names leave the loop. Parsing, Win32 reads,
        // matching (including regex timeouts) and serialization are all on the request thread.
        var (apps, managed) = await _daemon.InvokeAsync(() =>
        {
            Dictionary<nint, string?> homes = new(_daemon.Windows.ManagedCount);
            foreach (var (handle, window) in _daemon.Windows) homes.Add(handle, window.Workspace?.Name);
            return (_daemon.LoadedApps, homes);
        }).ConfigureAwait(false);

        var rules = ConfigLoader.ReadRuleFragment(kdl, apps, out var diagnostics, out var refusal);
        if (refusal is not null)
            return new(id, false, null, refusal + (diagnostics.Count == 0 ? "" : " " + string.Join("\n", diagnostics)));

        List<RulePreview.Window> windows = [];
        foreach (var handle in Win32Window.EnumerateTopLevel())
        {
            if (!managed.TryGetValue(handle, out string? home) && !Win32Window.IsVisible(handle)) continue;
            windows.Add(new(handle, home, WmDaemon.ToAttributes(handle)));
        }

        var report = RulePreview.Match(rules, apps, windows, diagnostics);
        return report is null ? new(id, false, null, "Preview exceeded its time budget; narrow the rule and try again.")
            : new(id, true, JsonSerializer.Serialize(report, IpcJsonContext.Default.InspectionReport));
    }
}

internal static class RulePreview
{
    internal readonly record struct Window(nint Handle, string? Workspace, WindowAttributes Attributes);

    internal static InspectionReport? Match(IReadOnlyList<WindowRule> rules, IReadOnlyDictionary<string, AppDefinition> apps,
        IReadOnlyList<Window> windows, IReadOnlyList<Diagnostic> diagnostics)
    {
        List<InspectionLine> lines = [new("Scope", $"{windows.Count} visible or managed top-level windows. Matcher results now; actions run only on their configured trigger.")];
        foreach (var d in diagnostics) lines.Add(new("Diagnostic", d.ToString()));
        long deadline = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency;
        foreach (var rule in rules)
        {
            int header = lines.Count;
            int matches = 0;
            foreach (var w in windows)
            {
                if (Stopwatch.GetTimestamp() >= deadline) return null;
                if (!rule.Matches(w.Attributes, apps)) continue;
                if (++matches > 50) continue;
                string title = w.Attributes.Title;
                if (title.Length > 160) title = title[..(char.IsHighSurrogate(title[159]) ? 159 : 160)] + "…";
                lines.Add(new($"0x{w.Handle:X}", $"{(title.Length == 0 ? "(untitled)" : title)} · {w.Attributes.ProcessName} [{w.Attributes.ClassName}] · " +
                    (w.Workspace is null ? "unmanaged" : $"workspace {w.Workspace}")));
            }
            string cap = matches > 50 ? " (first 50 shown)" : "";
            lines.Insert(header, new(rule.Name, $"{matches} {(matches == 1 ? "match" : "matches")}{cap} · on {WmDaemon.TriggerName(rule.Trigger)} · {rule.Commands.Describe()}"));
        }
        return new(lines);
    }
}
