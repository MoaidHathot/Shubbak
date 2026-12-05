using Shubbak.Config;
using Shubbak.Core.Commands;
using Shubbak.Ipc;
using Shubbak.Native;

namespace Shubbak.Wm;

public sealed partial class BindingTable
{
    // Called on the daemon thread, never in the input callback. Both the unmodified map and the
    // installed map are the actual compiled winners, including duplicate/overlay precedence.
    internal InspectionReport Explain(KeyBinding key, IReadOnlyList<ContextDefinition> contexts, bool suspended, string? resume)
    {
        var state = _state;
        var effective = state.ActiveMode?.Keys ?? state.Default;
        Span<int> variants = stackalloc int[81];
        int count = BindingChords.ExpandQuery(key, effective.ModifierMask | _baseMap.ModifierMask, variants);
        List<InspectionLine> lines = [new("Shortcut", key.Display)];
        if (state.ActiveModeName is { } mode) lines.Add(new("Binding mode", mode));
        bool resumes = suspended && resume is not null && KeyParser.TryParse(resume, default, out var native, out _)
            && native.VirtualKey == key.VirtualKey && native.Modifiers == (key.Modifiers & KeyParser.BasicMask);

        (Keybinding? Normal, KeyboardBinding? Current) ResolveVariant(int packed)
        {
            int mods = packed >>> 16;
            return (_baseMap.Bindings.GetValueOrDefault(Pack(mods & _baseMap.ModifierMask, key.VirtualKey))?.Binding,
                Capture(key.VirtualKey, (KeyModifiers)mods));
        }

        var first = ResolveVariant(variants[0]);
        bool same = true;
        for (int i = 1; i < count && same; i++) same = first == ResolveVariant(variants[i]);
        for (int i = 0; i < (same ? 1 : count); i++)
        {
            var (normal, current) = i == 0 ? first : ResolveVariant(variants[i]);
            string sides = same ? "" : $" ({(KeyModifiers)((variants[i] >>> 16) & KeyParser.SideMask)})";
            lines.Add(new("Normally" + sides, Describe(normal, "default bindings")));
            string now;
            if (suspended)
                now = resumes ? $"Resumes Shubbak through the native {resume} hotkey."
                    : resume is null ? "Suspended; keyboard released, no native resume shortcut registered."
                    : $"Suspended; keyboard released. Windows watches {resume} to resume.";
            else if (current is BoundShortcut bound)
            {
                string owner = "default bindings";
                if (bound.Mode is { } active) owner = $"mode '{active}'";
                else
                {
                    foreach (var context in contexts)
                    {
                        if (!context.Effects.Bindings.Any(b => ReferenceEquals(b, bound.Binding))) continue;
                        owner = $"context '{context.Name}'";
                        break;
                    }
                }
                now = Describe(bound.Binding, owner);
            }
            else now = current == KeyboardBinding.Suppress ? $"Swallowed by mode '{state.ActiveModeName}'; no command runs."
                : "Unbound; passed through to the application.";
            lines.Add(new("Currently" + sides, now));
        }
        if ((key.Modifiers & KeyParser.ModAltGraph) != 0 || (key.Modifiers & (KeyParser.ModAlt | KeyParser.ModControl)) == (KeyParser.ModAlt | KeyParser.ModControl))
            lines.Add(new("Input layout", "AltGr and Ctrl+Alt are distinct. On an AltGr layout, Left Ctrl + Right Alt produces AltGr."));
        return new(lines);
    }

    private static string Describe(Keybinding? binding, string owner)
    {
        if (binding is null) return "Unbound; passed through to the application.";
        string source = $"{owner}, line {binding.Span.Start.Line}";
        if (binding.Commands.Count == 0) return $"Disarmed by {source}; swallowed, no command runs.";
        string edge = binding.Release ? "on release" : binding.RepeatsOnHold ? "on press; repeats" : "on press; once";
        return $"{binding.CommandText ?? binding.Commands.Describe()} ({source}; {edge})";
    }
}
