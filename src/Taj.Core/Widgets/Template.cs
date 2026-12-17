using System.Globalization;
using System.Text;

namespace Taj.Core.Widgets;

/// <summary>
/// Substitutes <c>{{ source }}</c> placeholders in a widget's template.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately tiny. A bar template turns a handful of values into a short string;
/// a full expression language would be a large amount of code, a large amount of
/// documentation, and a new way for a config to fail at runtime.
/// </para>
/// <para>
/// Supported: <c>{{ name }}</c>, and <c>{{ name | filter }}</c> with a small set of
/// filters. Filters chain left to right.
/// </para>
/// <para>
/// The arithmetic filters - <c>round</c>, <c>add</c>, <c>sub</c>, <c>mul</c>, <c>div</c>,
/// <c>percent</c> - read the first number in the value and write a number back, so
/// <c>{{ mem | div:1024 | round:1 }} GB</c> turns megabytes into gigabytes without a
/// script in between. A value with no number in it, or an argument that is not one,
/// passes through unchanged for the same reason an unknown filter does: a bar that
/// shows the raw value is better than one that shows nothing.
/// </para>
/// </remarks>
public static class Template
{
    /// <summary>Renders a template against the given values.</summary>
    /// <param name="template">Text containing <c>{{ ... }}</c> placeholders.</param>
    /// <param name="values">Source name to current value.</param>
    public static string Render(string template, IReadOnlyDictionary<string, string?> values) =>
        Render(template, values, null);

    /// <summary>Blank templates leave the target free to inherit its containing pill's tooltip.</summary>
    internal static string? RenderTooltip(string? template, IReadOnlyDictionary<string, string?> values,
        WorkspacesWidget.WorkspaceEntry? entry = null)
    {
        if (template is null) return null;
        string text = Render(template, values, entry);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string Render(string template, IReadOnlyDictionary<string, string?> values,
        WorkspacesWidget.WorkspaceEntry? entry)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(values);

        if (!template.Contains("{{", StringComparison.Ordinal)) return template;

        var output = new StringBuilder(template.Length);
        int index = 0;

        while (index < template.Length)
        {
            int open = template.IndexOf("{{", index, StringComparison.Ordinal);

            if (open < 0)
            {
                output.Append(template, index, template.Length - index);
                break;
            }

            output.Append(template, index, open - index);

            int close = template.IndexOf("}}", open, StringComparison.Ordinal);

            if (close < 0)
            {
                // Unterminated: emit it literally rather than swallowing the rest of
                // the template, so the mistake is visible on the bar.
                output.Append(template, open, template.Length - open);
                break;
            }

            output.Append(Evaluate(template[(open + 2)..close], values, entry));
            index = close + 2;
        }

        return output.ToString();
    }

    /// <summary>The source names a template refers to.</summary>
    /// <remarks>
    /// Used to subscribe a widget to exactly the sources it needs, so it re-renders
    /// only when one of them changes.
    /// </remarks>
    public static IReadOnlyList<string> Dependencies(string template)
    {
        ArgumentNullException.ThrowIfNull(template);

        List<string> names = [];
        int index = 0;

        while (true)
        {
            int open = template.IndexOf("{{", index, StringComparison.Ordinal);
            if (open < 0) break;

            int close = template.IndexOf("}}", open, StringComparison.Ordinal);
            if (close < 0) break;

            string expression = template[(open + 2)..close];
            int pipe = expression.IndexOf('|', StringComparison.Ordinal);
            string name = (pipe < 0 ? expression : expression[..pipe]).Trim();

            if (name.Length > 0 && !names.Contains(name, StringComparer.Ordinal)) names.Add(name);

            index = close + 2;
        }

        return names;
    }

    private static string Evaluate(string expression, IReadOnlyDictionary<string, string?> values,
        WorkspacesWidget.WorkspaceEntry? entry)
    {
        string[] parts = expression.Split('|', StringSplitOptions.TrimEntries);

        string name = parts[0];

        // The pointer can be on a different workspace from the active one. Resolve
        // these two local names without copying the whole source map for each pill.
        string result = name switch
        {
            "workspace.name" when entry is { } item => item.Name,
            "workspace.label" when entry is { } item => item.Label,
            _ => values.GetValueOrDefault(name) ?? string.Empty,
        };

        for (int i = 1; i < parts.Length; i++) result = ApplyFilter(result, parts[i]);

        return result;
    }

    private static string ApplyFilter(string input, string filter)
    {
        // Filters take at most one argument, separated by a colon.
        int colon = filter.IndexOf(':', StringComparison.Ordinal);
        string name = (colon < 0 ? filter : filter[..colon]).Trim();
        string argument = colon < 0 ? string.Empty : filter[(colon + 1)..].Trim();

        switch (name.ToLowerInvariant())
        {
            case "truncate":
            {
                // The filter that earns its place: window titles are unbounded and
                // would otherwise push everything else off the bar.
                if (!int.TryParse(argument, out int max) || max <= 0) return input;
                return input.Length <= max ? input : string.Concat(input.AsSpan(0, max - 1), "\u2026");
            }

            case "upper": return input.ToUpperInvariant();
            case "lower": return input.ToLowerInvariant();
            case "trim": return input.Trim();

            case "default":
                return input.Length == 0 ? argument : input;

            case "then":
                // The other half of `default`: something when there is a value, nothing
                // when there is not. What turns `{{ context.camera-in-use }}` into an
                // icon that is there while the camera is on and gone when it is not -
                // the widget hides on empty, so the value only has to be non-empty.
                return input.Length == 0 ? string.Empty : argument;

            case "pad":
            {
                if (!int.TryParse(argument, out int width)) return input;
                return width < 0 ? input.PadLeft(-width) : input.PadRight(width);
            }

            case "replace":
            {
                // replace:from,to
                int comma = argument.IndexOf(',', StringComparison.Ordinal);
                if (comma <= 0) return input;

                return input.Replace(
                    argument[..comma], argument[(comma + 1)..], StringComparison.Ordinal);
            }

            case "icon":
                return LayoutIcon(input);

            case "state-icon":
                return StateIcon(input);

            case "round":
            {
                // No argument is whole numbers. Fixed decimals rather than "up to", so a
                // value that happens to land on .0 is as wide as the one before it and
                // the widget beside it does not jitter.
                if (!Numbers.TryParseFirst(input, out double n)) return input;
                int decimals = argument.Length == 0 ? 0 : int.TryParse(argument, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) ? d : -1;
                return decimals < 0 ? input : Numbers.Format(n, decimals);
            }

            case "add" or "sub" or "mul" or "div":
            {
                if (!Numbers.TryParseFirst(input, out double n) || !Numbers.TryParseFirst(argument, out double by)) return input;

                // Dividing by nothing is not a number anyone wants on a bar; the value
                // stays as it was, which at least says what it is.
                if (name == "div" && by == 0) return input;

                return Numbers.Format(name switch
                {
                    "add" => n + by,
                    "sub" => n - by,
                    "mul" => n * by,
                    _ => n / by,
                });
            }

            case "percent":
            {
                // Of the argument, or of one: `used | percent:total` for a share and
                // `ratio | percent` for a fraction already between nought and one. Whole
                // numbers, because a percentage with decimals is a readout nobody asked for.
                if (!Numbers.TryParseFirst(input, out double n)) return input;

                double of = 1;
                if (argument.Length > 0 && (!Numbers.TryParseFirst(argument, out of) || of == 0)) return input;

                return Numbers.Format(n / of * 100, 0);
            }

            case "map":
                return Map(input, argument);

            default:
                // An unknown filter passes the value through unchanged rather than
                // blanking the widget, so a typo degrades gracefully.
                return input;
        }
    }

    /// <summary>
    /// Replaces a value with what a table says: <c>map:splith=H,splitv=V</c>, matched
    /// without regard to case, with <c>*</c> as the entry for anything the table does
    /// not name. A value the table does not name, and no <c>*</c>, passes through.
    /// </summary>
    /// <remarks>
    /// The general shape of <c>icon</c> and <c>state-icon</c>, for the values those two
    /// were never going to know about: a script's <c>on</c> and <c>off</c> into two
    /// glyphs, a layout name of the user's own into a character. Pairs are split at the
    /// comma and the first equals sign, so a glyph may not contain either - which no
    /// glyph does.
    /// </remarks>
    private static string Map(string input, string table)
    {
        ReadOnlySpan<char> subject = input.AsSpan().Trim();
        ReadOnlySpan<char> fallback = default;
        bool hasFallback = false;

        foreach (Range range in table.AsSpan().Split(','))
        {
            ReadOnlySpan<char> pair = table.AsSpan()[range];
            int equals = pair.IndexOf('=');
            if (equals < 0) continue;

            ReadOnlySpan<char> key = pair[..equals].Trim();
            ReadOnlySpan<char> value = pair[(equals + 1)..].Trim();

            // Only the entry that is used becomes a string; the table is walked on
            // every render, and most of its entries are not the one.
            if (key.Equals(subject, StringComparison.OrdinalIgnoreCase)) return value.ToString();

            if (!hasFallback && key.Length == 1 && key[0] == '*')
            {
                fallback = value;
                hasFallback = true;
            }
        }

        return hasFallback ? fallback.ToString() : input;
    }

    /// <summary>
    /// Replaces a layout name with a glyph that shows its shape.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The word "splith" says nothing at a glance, and at bar size it is a smear.
    /// A glyph that looks like the arrangement it names is read without being read.
    /// </para>
    /// <para>
    /// Box-drawing and block characters rather than an icon font, so it needs nothing
    /// installed. An unrecognised layout keeps its name, which is what a custom layout
    /// should do.
    /// </para>
    /// <para>
    /// Every glyph here is one that Segoe UI Variable Text actually has. The geometric
    /// shapes that read most obviously - the half-filled squares at U+25E7 and U+25E8,
    /// and U+229E for a grid - are in neither Segoe UI Variable nor Segoe UI, so six of
    /// the eleven layouts drew a borrowed glyph from a substitute font at a width the
    /// layout had not reserved, and came out clipped. The quadrant and box-drawing
    /// characters below say the same thing and are present.
    /// </para>
    /// </remarks>
    private static string LayoutIcon(string layout) => layout switch
    {
        "splith" => "\u2502\u2502",              // ││  side by side
        "splitv" => "\u2261",                    // ≡   stacked
        "fibonacci" => "\u2524",                 // ┤   one large pane, the rest divided
        "fibonacci-v" => "\u252C",               // ┬
        "fibonacci-mirrored" => "\u251C",        // ├
        "master-left" => "\u258C",               // ▌   master fills the left half
        "master-right" => "\u2590",              // ▐
        "master-top" => "\u2580",                // ▀
        "master-bottom" => "\u2584",             // ▄
        "grid" => "\u253C",                      // ┼   divided both ways
        "monocle" => "\u25A0",                   // ■
        _ => layout,
    };

    /// <summary>
    /// Replaces a window state with a glyph, or nothing when the state is ordinary.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the states worth interrupting someone about get a glyph. Tiling is what
    /// a window normally is, and a marker that is always lit is not a marker - so
    /// those return the empty string, which a widget with <c>hide-when-empty</c>
    /// then removes from the bar entirely rather than leaving a gap.
    /// </para>
    /// <para>
    /// The outline and filled squares are deliberately a pair: one hollow for a
    /// window that has stopped at the bar, one solid for a window that has covered
    /// it. That reads as an intensity without needing a legend.
    /// </para>
    /// <para>
    /// Both are inside the range Segoe UI Variable Text actually covers, for the same
    /// reason the layout glyphs are - a borrowed glyph from a substitute font is
    /// measured at one width and drawn at another, and comes out clipped.
    /// </para>
    /// </remarks>
    private static string StateIcon(string state) => state switch
    {
        "fullscreen" => "\u25A1",                // □   fills the work area
        "monitorfullscreen" => "\u25A0",         // ■   fills the monitor, bar included
        _ => string.Empty,
    };
}
