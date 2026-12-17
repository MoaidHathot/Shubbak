using System.Text;
using Shubbak.Config;
using Shubbak.Core.Geometry;
using Shubbak.Core.Rendering;
using Shubbak.Ui.Layout;
using Taj.Core.Sources;

namespace Taj.Core.Widgets;

/// <summary>
/// Produces part of the bar's visual tree, from one or more sources.
/// </summary>
/// <remarks>
/// The extension point for anything the declarative widgets cannot express - a
/// sparkline, a graph, a custom indicator. Most widgets never need this: a template
/// bound to a source covers the overwhelming majority, which is the point.
/// </remarks>
public interface IWidget
{
    string Id { get; }

    /// <summary>Source names this widget re-renders for.</summary>
    IReadOnlyList<string> Dependencies { get; }

    /// <summary>Builds the widget's subtree from the current source values.</summary>
    VisualNode Build(IReadOnlyDictionary<string, string?> values);
}

/// <summary>Common template binding for the built-in widgets.</summary>
public abstract class Widget(string id) : IWidget
{
    private IReadOnlyList<string>? _combined;

    public string Id { get; } = id;

    /// <summary>Literal text or a template, independent of whether the widget is a control.</summary>
    public string? Tooltip { get; init; }

    /// <summary>
    /// A readout may name a source only in its tooltip. Include it even when a change
    /// to conditions or a layout's pane count replaces the widget's own source list.
    /// </summary>
    public IReadOnlyList<string> Dependencies
    {
        get => Tooltip is null ? field : _combined ??=
            [.. field.Union(Template.Dependencies(Tooltip), StringComparer.OrdinalIgnoreCase)];
        protected set
        {
            field = value;
            _combined = null;
        }
    } = [];

    public abstract VisualNode Build(IReadOnlyDictionary<string, string?> values);
}

/// <summary>
/// A style to use when a widget's value matches, or fails to match.
/// </summary>
/// <param name="Value">The text to compare against, case-insensitively.</param>
/// <param name="Style">The style to use instead when the condition holds.</param>
/// <param name="Negate">
/// True to apply the style when the value is <i>anything but</i> <paramref name="Value"/>.
/// </param>
/// <param name="Source">
/// The source to test instead of the rendered text, when they differ.
/// </param>
/// <remarks>
/// <para>
/// The bar's job is to be read at a glance, and a value that matters is one that
/// should look different rather than one the user has to actually read. A keyboard
/// showing a language you did not mean to be in, a battery below ten percent, a
/// microphone that is live: all the same shape of problem, and none of them worth a
/// widget type of their own.
/// </para>
/// <para>
/// Testing a source rather than the rendered text matters wherever a filter has
/// already transformed the value. The layout widget renders its name as a glyph, so
/// matching the text means writing box-drawing characters into the config and keeping
/// them in step with the glyph the filter happens to choose; matching the source means
/// writing the layout's name.
/// </para>
/// <para>
/// A condition may be numeric instead: <see cref="Above"/>, <see cref="Below"/>, or
/// both for a band. Then the subject is read as a number - its first one, so <c>87%</c>
/// is eighty-seven - and compared, and <see cref="Value"/> is not consulted. A
/// subject with no number in it fails a numeric condition, since a battery that has
/// not reported yet is not below ten percent.
/// </para>
/// </remarks>
public readonly record struct WidgetCondition(
    string Value,
    VisualStyle Style,
    bool Negate = false,
    string? Source = null)
{
    /// <summary>The number the subject has to be strictly greater than, if any.</summary>
    public double? Above { get; init; }

    /// <summary>The number the subject has to be strictly less than, if any.</summary>
    public double? Below { get; init; }

    /// <summary>Whether this compares a number rather than a text.</summary>
    public bool IsNumeric => Above is not null || Below is not null;

    /// <summary>Whether the condition holds for what the widget is showing or reading.</summary>
    public bool Holds(string? subject)
    {
        if (IsNumeric)
        {
            if (!Numbers.TryParseFirst(subject, out double number)) return false;

            return HoldsNumber(number);
        }

        bool matches = string.Equals(Value, subject ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        return matches != Negate;
    }

    /// <summary>
    /// Whether a numeric condition holds for a number already in hand, so a widget
    /// that has the number need not write it out as text to be read back in.
    /// </summary>
    /// <remarks>False for a textual condition: a number is not a word.</remarks>
    public bool HoldsNumber(double number) =>
        IsNumeric && (Above is not { } above || number > above) && (Below is not { } below || number < below);
}

/// <summary>
/// A widget that renders a template into a single text node.
/// </summary>
/// <remarks>
/// Covers nearly every widget anyone actually writes: clock, window title, CPU,
/// battery, network, and anything driven by an external script. Declaring one takes
/// a few lines of config and no code.
/// </remarks>
public sealed class TemplateWidget : Widget
{
    private readonly string _template;
    private readonly IReadOnlyList<string> _templateDependencies;
    private IReadOnlyList<WidgetCondition> _conditions = [];

    public TemplateWidget(string id, string template, VisualStyle style, BoxStyle box = default) : base(id)
    {
        _template = template ?? throw new ArgumentNullException(nameof(template));
        Style = style;
        Box = box;
        _templateDependencies = Template.Dependencies(template);
        Dependencies = _templateDependencies;
    }

    public VisualStyle Style { get; set; }

    public BoxStyle Box { get; set; }

    /// <summary>Command sent to the window manager when clicked. Shorthand for <see cref="Actions"/>.</summary>
    public string? OnClick
    {
        get => Actions.Click;
        set => Actions = Actions with { Click = value };
    }

    /// <summary>What the pointer does here: a command per gesture, or nothing.</summary>
    public PointerActions Actions { get; set; } = PointerActions.None;

    /// <summary>
    /// Whether an empty result hides the widget entirely.
    /// </summary>
    /// <remarks>
    /// On by default. A widget whose value is momentarily unavailable should leave no
    /// trace rather than an empty box with padding and a background, which looks like
    /// a rendering fault.
    /// </remarks>
    public bool HideWhenEmpty { get; set; } = true;

    /// <summary>Styles that replace the default one when a value matches.</summary>
    /// <remarks>
    /// Checked in order, first match wins, so the config reads top to bottom the way
    /// it is written.
    /// </remarks>
    public IReadOnlyList<WidgetCondition> Conditions
    {
        get => _conditions;

        set
        {
            _conditions = value ?? [];

            string[] extra = [.. _conditions
                .Select(c => c.Source)
                .OfType<string>()
                .Where(s => !_templateDependencies.Contains(s, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)];

            Dependencies = extra.Length == 0 ? _templateDependencies : [.. _templateDependencies, .. extra];
        }
    }

    /// <summary>
    /// Colours to use while the pointer is over the widget, or null to derive them.
    /// </summary>
    /// <remarks>
    /// Only a widget with a gesture changes colour under the pointer: the
    /// response is how a pointer interface admits that something is a control, and a
    /// readout that lit up when hovered would be claiming to be one. Written as
    /// <c>hover-background</c> and <c>hover-colour</c>; what is not written is derived
    /// from the style the widget is showing at that moment, so a red pill hovers as a
    /// lighter red pill and a bare glyph gains the same faint pill the workspaces do.
    /// </remarks>
    public VisualStyle? HoverStyle { get; set; }

    public override VisualNode Build(IReadOnlyDictionary<string, string?> values)
    {
        string text = Template.Render(_template, values);
        VisualStyle style = StyleFor(text, values);

        var node = new VisualNode
        {
            Id = Id,
            Kind = VisualKind.Text,
            Text = text,
            Tooltip = Template.RenderTooltip(Tooltip, values),
            Style = style,
            Box = Box,
            Visible = !HideWhenEmpty || text.Length > 0,
            HoverStyle = Actions.Any ? Hovered(style) : null,
        };

        Actions.ApplyTo(node);
        return node;
    }

    /// <summary>
    /// The style while hovered, from what was written and what the widget is showing.
    /// </summary>
    /// <remarks>
    /// Derived from the style in force rather than the default one, so a widget whose
    /// <c>when</c> block turned it red hovers as lighter red rather than snapping back
    /// to the colour it would have had otherwise. A widget with a background is
    /// lightened towards white by a fifth; one without gains the faint white pill the
    /// workspaces use, rounded the same way, which is the one hover the whole bar
    /// speaks.
    /// </remarks>
    private VisualStyle Hovered(VisualStyle style) => Hover.Fill(style, HoverStyle) with
    {
        Foreground = HoverStyle is { } hover && !hover.Foreground.IsTransparent ? hover.Foreground : style.Foreground,
        CornerRadius = Math.Max(style.CornerRadius, 4),
    };

    private VisualStyle StyleFor(string text, IReadOnlyDictionary<string, string?> values)
    {
        IReadOnlyList<WidgetCondition> conditions = _conditions;

        // Indexed rather than foreach: enumerating the list through its interface
        // boxes the enumerator, once per widget with a condition on every rebuild of
        // the tree. Measured at a hundred bytes a build on the example bar - small,
        // and the whole of what this method allocated.
        for (int i = 0; i < conditions.Count; i++)
        {
            WidgetCondition condition = conditions[i];

            // The rendered text unless the condition names a source. A filter may have
            // transformed the value out of recognition - the layout widget renders a
            // name as a glyph - and a condition should be able to test what the value
            // is rather than what it ended up looking like.
            string subject = condition.Source is null
                ? text
                : values.GetValueOrDefault(condition.Source) ?? string.Empty;

            if (condition.Holds(subject)) return condition.Style;
        }

        return Style;
    }
}

/// <summary>
/// The workspace indicator.
/// </summary>
/// <remarks>
/// The one widget that genuinely needs code rather than a template, because it
/// produces a variable number of children with per-child state and per-child click
/// commands. Clicking a workspace sends the same <c>focus --workspace</c> command a
/// keybinding would, so the two cannot diverge.
/// </remarks>
public sealed class WorkspacesWidget : Widget
{
    public WorkspacesWidget(string id) : base(id) => Dependencies = ["workspaces"];

    /// <summary>Style for the workspace showing on this monitor.</summary>
    public VisualStyle ActiveStyle { get; set; } = VisualStyle.Default;

    /// <summary>
    /// Style for the workspace holding input focus, when it differs from
    /// <see cref="ActiveStyle"/>.
    /// </summary>
    /// <remarks>
    /// Null falls back to <see cref="ActiveStyle"/>, which is right for a single
    /// monitor - there the focused workspace and the displayed one are always the
    /// same. With several, marking every monitor's displayed workspace identically
    /// makes it impossible to see which one the keyboard is talking to.
    /// </remarks>
    public VisualStyle? FocusedStyle { get; set; }

    /// <summary>Style for workspaces with windows on them.</summary>
    public VisualStyle OccupiedStyle { get; set; } = VisualStyle.Default;

    /// <summary>Style for empty, inactive workspaces.</summary>
    public VisualStyle EmptyStyle { get; set; } = VisualStyle.Default;

    /// <summary>
    /// Style while the pointer is over a workspace.
    /// </summary>
    /// <remarks>
    /// Workspaces are clickable, and nothing about them says so. A hover response is
    /// how a pointer interface admits that - without it the bar reads as a readout
    /// rather than a control.
    /// </remarks>
    public VisualStyle? HoverStyle { get; set; }

    /// <summary>
    /// Whether to hide empty workspaces that are not active.
    /// </summary>
    /// <remarks>
    /// Off by default. With nineteen declared workspaces, hiding the empty ones makes
    /// the indicator jump about as windows open and close, and positional muscle
    /// memory stops working.
    /// </remarks>
    public bool HideEmpty { get; set; }

    public BoxStyle ItemBox { get; set; } = new(Padding: Edges.Symmetric(8, 2));

    public int Gap { get; set; } = 2;

    /// <summary>
    /// Whether the wheel over the list steps to the previous or next workspace. On by
    /// default; <c>scroll=#false</c> turns it off.
    /// </summary>
    public bool Scrolls { get; set; } = true;

    public override VisualNode Build(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var container = new VisualNode
        {
            Id = Id,
            Kind = VisualKind.Container,
            Direction = FlexDirection.Row,
            Align = AlignItems.Stretch,
            Gap = Gap,
        };

        values.TryGetValue("workspaces", out string? encoded);

        // Every workspace the bar knows, hidden ones included: the wheel steps through
        // all of them, since an empty workspace is exactly where somebody scrolling
        // may want to go. The active one on this display is where the step starts.
        WorkspaceEntry[] all = [.. Decode(encoded)];
        int active = Array.FindIndex(all, e => e.Active);

        if (Scrolls && all.Length > 1 && active >= 0)
        {
            container.OnScrollUp = $"focus --workspace {CommandParser.Quote(all[(active - 1 + all.Length) % all.Length].Name)}";
            container.OnScrollDown = $"focus --workspace {CommandParser.Quote(all[(active + 1) % all.Length].Name)}";
        }

        foreach (WorkspaceEntry entry in all)
        {
            if (HideEmpty && !entry.Active && !entry.HasWindows) continue;

            // Four states, most specific first. Focused is a refinement of active,
            // so it only wins when a style has been given for it.
            VisualStyle style = entry switch
            {
                { Focused: true } when FocusedStyle is { } focused => focused,
                { Active: true } => ActiveStyle,
                { HasWindows: true } => OccupiedStyle,
                _ => EmptyStyle,
            };

            container.Add(new VisualNode
            {
                Id = $"{Id}.{entry.Name}",
                Kind = VisualKind.Text,
                Text = entry.Label,
                Tooltip = Template.RenderTooltip(Tooltip, values, entry),
                Style = style,
                Box = ItemBox,

                // Keeps whatever the state gave it and changes only what hover says,
                // so hovering an active workspace does not blank its accent - its
                // gradient included, when the state's pill is one.
                HoverStyle = HoverStyle is { } hover
                    ? style with
                    {
                        Foreground = hover.Foreground,
                        Background = hover.HasBackground ? hover.Background : style.Background,
                        Gradient = hover.HasBackground ? hover.Gradient : style.Gradient,
                    }
                    : null,

                // Quoted, because workspace names include characters the command
                // tokeniser would otherwise treat as syntax - the author's config
                // has workspaces named `-`, `\` and `'`. Through the shared spelling,
                // so a name that is itself a double quote is written in single ones
                // rather than as an empty string.
                OnClick = $"focus --workspace {CommandParser.Quote(entry.Name)}",
            });
        }

        return container;
    }

    /// <summary>One workspace as encoded by the bar host.</summary>
    /// <param name="Name">Identifier used by commands.</param>
    /// <param name="Label">What to display.</param>
    /// <param name="Active">Whether it is showing on its monitor.</param>
    /// <param name="HasWindows">Whether it holds any windows.</param>
    /// <param name="Focused">
    /// Whether it holds input focus. Only one workspace does, whereas one per monitor
    /// is <paramref name="Active"/>.
    /// </param>
    public readonly record struct WorkspaceEntry(
        string Name, string Label, bool Active, bool HasWindows, bool Focused = false);

    /// <summary>
    /// Decodes the compact workspace description.
    /// </summary>
    /// <remarks>
    /// A tab-and-pipe separated string rather than JSON. Sources carry strings by
    /// design - that uniformity is what lets a script-backed source and a built-in one
    /// be interchangeable - so this widget encodes its structure into one.
    /// </remarks>
    public static IEnumerable<WorkspaceEntry> Decode(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded)) yield break;

        foreach (string record in SplitUnescaped(encoded, '\t'))
        {
            if (record.Length == 0) continue;

            string[] fields = [.. SplitUnescaped(record, '|').Select(Unescape)];
            if (fields.Length < 4) continue;

            yield return new WorkspaceEntry(
                fields[0],
                fields[1],
                fields[2] == "1",
                fields[3] == "1",

                // Optional, so a host that predates the field still decodes cleanly.
                fields.Length > 4 && fields[4] == "1");
        }
    }

    /// <summary>
    /// Encodes workspaces for the source.
    /// </summary>
    /// <remarks>
    /// Names and labels are escaped, since the separators are ordinary characters: a
    /// workspace called <c>web | mail</c> used to split into two half-records that were
    /// each too short to decode, and the widget showed nothing for it - and, because
    /// every record after it shifted by a field, nothing right for the rest either.
    /// </remarks>
    public static string Encode(IEnumerable<WorkspaceEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        return string.Join('\t', entries.Select(e =>
            $"{Escape(e.Name)}|{Escape(e.Label)}|{(e.Active ? '1' : '0')}|" +
            $"{(e.HasWindows ? '1' : '0')}|{(e.Focused ? '1' : '0')}"));
    }

    /// <summary>Backslash-escapes the two separators and the backslash itself.</summary>
    private static string Escape(string text)
    {
        if (text.AsSpan().IndexOfAny('\\', '|', '\t') < 0) return text;

        var sb = new StringBuilder(text.Length + 4);

        foreach (char ch in text)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '|': sb.Append(@"\|"); break;
                case '\t': sb.Append(@"\t"); break;
                default: sb.Append(ch); break;
            }
        }

        return sb.ToString();
    }

    private static string Unescape(string text)
    {
        if (!text.Contains('\\')) return text;

        var sb = new StringBuilder(text.Length);

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                sb.Append(text[i] == 't' ? '\t' : text[i]);
                continue;
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    /// <summary>Splits at every separator not preceded by an odd run of backslashes, keeping the escapes.</summary>
    private static IEnumerable<string> SplitUnescaped(string text, char separator)
    {
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                // The escape and whatever it escapes stay together, whichever it is.
                i++;
                continue;
            }

            if (text[i] == separator)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }

        yield return text[start..];
    }
}

/// <summary>A fixed or flexible gap.</summary>
public sealed class SpacerWidget : Widget
{
    public SpacerWidget(string id, int? width = null, double grow = 1) : base(id)
    {
        Width = width;
        Grow = grow;
    }

    public int? Width { get; }

    public double Grow { get; }

    public override VisualNode Build(IReadOnlyDictionary<string, string?> values) => new()
    {
        Id = Id,
        Kind = VisualKind.Spacer,
        Tooltip = Template.RenderTooltip(Tooltip, values),
        Box = new BoxStyle(Width: Width, Grow: Width is null ? Grow : 0),
    };
}
