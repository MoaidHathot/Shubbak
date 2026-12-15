using Shubbak.Ui.Layout;

namespace Taj.Core.Widgets;

/// <summary>
/// Several widgets drawn as one: one pill behind them all, one hover, one click.
/// </summary>
/// <remarks>
/// <para>
/// A pill used to belong to a single widget, so anything made of two - a picture and
/// the words beside it - was two pills or none. A session on the bar is the commonest
/// case: the harness's own logo, then the session's name, tinted together by what the
/// session is doing. As two widgets the logo sat outside the tint, and the space
/// between a logo and its own name was the space between one session and the next.
/// </para>
/// <para>
/// Laid out as a zone is - a row, its widgets stretched to the band - and hidden while
/// every widget in it is, for the reason an empty widget leaves no box. A <c>when</c> on
/// the group tests the source it names with <c>of=</c>: the group shows no text of its
/// own to compare. The widgets inside inherit the group's colour and font unless they
/// say otherwise, and keep their own conditions, so a name can change colour while
/// the pill behind it changes tint.
/// </para>
/// </remarks>
public sealed class GroupWidget : IWidget
{
    private readonly IReadOnlyList<IWidget> _children;
    private IReadOnlyList<WidgetCondition> _conditions = [];

    public GroupWidget(string id, IReadOnlyList<IWidget> children, VisualStyle style, BoxStyle box = default)
    {
        Id = id;
        _children = children ?? throw new ArgumentNullException(nameof(children));
        Style = style;
        Box = box;
        Dependencies = ChildDependencies();
    }

    public string Id { get; }

    /// <summary>The widgets inside, left to right.</summary>
    public IReadOnlyList<IWidget> Children => _children;

    /// <summary>Everything the widgets inside read, and every source a condition tests.</summary>
    public IReadOnlyList<string> Dependencies { get; private set; }

    public VisualStyle Style { get; }

    public BoxStyle Box { get; }

    /// <summary>Space between the widgets inside.</summary>
    public int Gap { get; init; }

    /// <summary>What the pointer does anywhere on the group, unless a widget inside says otherwise.</summary>
    public PointerActions Actions { get; set; } = PointerActions.None;

    /// <summary>The <c>hover-background</c> written for the group, or null to derive one.</summary>
    public VisualStyle? HoverStyle { get; set; }

    /// <summary>Styles that replace the group's own while the source each names matches; first match wins.</summary>
    public IReadOnlyList<WidgetCondition> Conditions
    {
        get => _conditions;

        set
        {
            _conditions = value ?? [];
            Dependencies = ChildDependencies();
        }
    }

    public VisualNode Build(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        VisualStyle style = StyleFor(values);

        var node = new VisualNode
        {
            Id = Id,
            Kind = VisualKind.Container,
            Direction = FlexDirection.Row,
            Align = AlignItems.Stretch,
            Gap = Gap,
            Box = Box,
            Style = style,
        };

        bool anyVisible = false;

        for (int i = 0; i < _children.Count; i++)
        {
            VisualNode child = _children[i].Build(values);
            node.Add(child);
            anyVisible |= child.Visible;
        }

        node.Visible = anyVisible;
        node.HoverStyle = Actions.Any
            ? Hover.Fill(style, HoverStyle) with { CornerRadius = Math.Max(style.CornerRadius, 4) }
            : null;

        Actions.ApplyTo(node);
        return node;
    }

    private VisualStyle StyleFor(IReadOnlyDictionary<string, string?> values)
    {
        IReadOnlyList<WidgetCondition> conditions = _conditions;

        for (int i = 0; i < conditions.Count; i++)
        {
            WidgetCondition condition = conditions[i];

            string subject = condition.Source is null
                ? string.Empty
                : values.GetValueOrDefault(condition.Source) ?? string.Empty;

            if (condition.Holds(subject)) return condition.Style;
        }

        return Style;
    }

    private string[] ChildDependencies()
    {
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
        List<string> ordered = [];

        foreach (IWidget child in _children)
            foreach (string key in child.Dependencies)
                if (keys.Add(key)) ordered.Add(key);

        foreach (WidgetCondition condition in _conditions)
            if (condition.Source is { } source && keys.Add(source)) ordered.Add(source);

        return [.. ordered];
    }
}
