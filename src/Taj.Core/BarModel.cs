using Shubbak.Core.Diagnostics;
using Shubbak.Core.Geometry;
using Shubbak.Core.Rendering;
using Shubbak.Ui.Layout;
using Taj.Core.Sources;
using Taj.Core.Widgets;

namespace Taj.Core;

/// <summary>Where a bar sits on its monitor.</summary>
public enum BarEdge
{
    Top,
    Bottom,
}

/// <summary>
/// The material the compositor is asked to draw behind the bar.
/// </summary>
/// <remarks>
/// <para>
/// Windows 11 only; older systems ignore the request and the bar's own background
/// is all there is, which with an opaque colour is exactly the bar there was before.
/// A backdrop only shows through pixels the bar leaves translucent, so it pairs with
/// a <c>background</c> carrying alpha - with an opaque one nothing of it is seen.
/// </para>
/// <para>
/// The numbers are the compositor's own (<c>DWM_SYSTEMBACKDROP_TYPE</c>), so the
/// host passes the value straight through.
/// </para>
/// </remarks>
public enum BarBackdrop
{
    /// <summary>Nothing behind the bar: translucent pixels show the desktop as it is.</summary>
    None = 1,

    /// <summary>Mica: a tinted, blurred rendering of the wallpaper.</summary>
    Mica = 2,

    /// <summary>Acrylic: a live blur of whatever is behind the bar.</summary>
    Acrylic = 3,

    /// <summary>Mica Alt: the stronger tint used behind tabs.</summary>
    Tabbed = 4,
}

/// <summary>One bar's appearance and contents.</summary>
/// <param name="Name">Profile name, referenced by bar rules.</param>
/// <param name="Edge">Which edge of the monitor.</param>
/// <param name="Height">Height in device-independent pixels.</param>
/// <param name="Background">
/// Bar background colour. Alpha is honoured: a translucent colour makes a
/// translucent bar, through which the <see cref="Backdrop"/> or the desktop shows.
/// </param>
/// <param name="Padding">
/// Space inside the bar: <c>padding</c> at its two ends, and <c>inset</c> above and below
/// the widgets, so a pill can float inside the bar rather than run from edge to edge.
/// </param>
/// <param name="Zones">
/// Top-level regions, laid out left to right. Three is only a convention; a profile
/// may declare as many as it likes, each with its own alignment and growth.
/// </param>
public sealed record BarProfile(
    string Name,
    BarEdge Edge,
    int Height,
    Colour Background,
    Edges Padding,
    IReadOnlyList<BarZone> Zones)
{
    /// <summary>The fallback tooltip template for the whole bar.</summary>
    public string? Tooltip { get; init; }

    /// <summary>What the compositor draws behind translucent pixels.</summary>
    public BarBackdrop Backdrop { get; init; } = BarBackdrop.None;

    /// <summary>
    /// Space between the bar and the edges of the monitor it is docked to, in pixels.
    /// </summary>
    /// <remarks>
    /// Zero is a bar that runs edge to edge. Anything more makes it float: inset from
    /// the top (or bottom) and from both sides, with the desktop showing around it.
    /// The strip reserved from other windows grows to keep the same room on the
    /// inner side as on the outer, so the bar sits in the middle of its gap.
    /// </remarks>
    public int Margin { get; init; }

    /// <summary>Corner radius of the bar itself, in pixels.</summary>
    /// <remarks>
    /// Meant for a floating bar. Applied to a docked one it rounds the corners that
    /// touch the screen edge too, which shows the desktop through the gaps.
    /// </remarks>
    public int Radius { get; init; }

    /// <summary>
    /// A one-pixel line along the bar's edge, or transparent for none.
    /// </summary>
    /// <remarks>
    /// An outline on a floating bar. On a docked bar only the edge that faces the
    /// windows gets it - a hairline along the top of the screen, and down the sides
    /// of every monitor, would mark nothing.
    /// </remarks>
    public Colour Border { get; init; } = Colour.Transparent;

    /// <summary>The background as a gradient, or null for the plain <see cref="BarProfile.Background"/>.</summary>
    /// <remarks>
    /// <see cref="BarProfile.Background"/> holds the gradient's average alongside it, which is the
    /// colour that decides whether the backdrop comes out dark or light.
    /// </remarks>
    public Gradient? BackgroundGradient { get; init; }

    /// <summary>The border as a gradient, or null for the plain <see cref="Border"/>.</summary>
    public Gradient? BorderGradient { get; init; }

    /// <summary>Whether the bar is inset from the monitor edges rather than docked to them.</summary>
    public bool IsFloating => Margin > 0;

    /// <summary>
    /// The style of the bar's own surface: the node everything else sits in.
    /// </summary>
    /// <remarks>
    /// Owned by the profile rather than assembled in the model so a test can ask a
    /// profile what it will look like, and so the rule about which edges a docked bar
    /// borders lives in one place.
    /// </remarks>
    public VisualStyle SurfaceStyle => VisualStyle.Default with
    {
        Background = Background,
        Gradient = BackgroundGradient,
        CornerRadius = Math.Max(0, Radius),
        BorderColour = Border,
        BorderGradient = BorderGradient,
        BorderWidth = Border.IsTransparent && BorderGradient is null ? 0 : 1,
        BorderSides = IsFloating
            ? BorderSides.All
            : Edge == BarEdge.Top ? BorderSides.Bottom : BorderSides.Top,
    };
}

/// <summary>A region of a bar.</summary>
/// <param name="Id">Identifier, for styling and diagnostics.</param>
/// <param name="Justify">How its widgets are distributed.</param>
/// <param name="Grow">Share of leftover width.</param>
/// <param name="Gap">Space between widgets.</param>
/// <param name="Widgets">What it contains.</param>
public sealed record BarZone(
    string Id,
    JustifyContent Justify,
    double Grow,
    int Gap,
    IReadOnlyList<IWidget> Widgets)
{
    /// <summary>The fallback tooltip template for this zone, including its gaps.</summary>
    public string? Tooltip { get; init; }

    /// <summary>
    /// What is drawn behind the zone's widgets: nothing, unless the zone is an island.
    /// </summary>
    /// <remarks>
    /// A <c>background</c>, <c>radius</c> and <c>border</c> on a zone make it one pill
    /// that groups its widgets - the clock and the things beside it, say - rather than
    /// a background on each of them.
    /// </remarks>
    public VisualStyle Style { get; init; } = VisualStyle.Default;

    /// <summary>Room inside the island at either end, in device-independent pixels.</summary>
    public int Padding { get; init; }

    /// <summary>Whether the zone draws anything of its own.</summary>
    public bool IsIsland => Style.HasBackground || Style.HasBorder;
}

/// <summary>
/// Builds a bar's visual tree and keeps it in step with its sources.
/// </summary>
/// <remarks>
/// <para>
/// The layer between the reactive sources and the renderer. It owns the current
/// values, rebuilds the tree when a value a widget depends on changes, and reports
/// that a redraw is needed. It knows nothing about drawing.
/// </para>
/// <para>
/// Rebuilding the whole tree on a change is deliberate. The tree is a few dozen
/// small objects; building it is far cheaper than the diffing machinery needed to
/// avoid building it, and it makes every render a pure function of the current
/// values - which is what makes the output testable.
/// </para>
/// </remarks>
public sealed class BarModel : IDisposable
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ISource> _sources = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    private BarProfile _profile;
    private HashSet<string> _dependencies;
    private bool _dirty = true;
    private bool _disposed;

    public BarModel(BarProfile profile)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _dependencies = DependenciesOf(profile);
    }

    /// <summary>
    /// Every value some widget of a profile reads, so a value nobody displays does not
    /// cost a rebuild.
    /// </summary>
    /// <remarks>
    /// The documentation has said since the beginning that widgets re-render only when
    /// a source they use changes; every widget computed its dependencies for that, and
    /// the model read none of them. A clock ticking twice a second rebuilt a bar that
    /// showed no clock.
    /// </remarks>
    private static HashSet<string> DependenciesOf(BarProfile profile)
    {
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);

        if (profile.Tooltip is { } tip) keys.UnionWith(Template.Dependencies(tip));

        foreach (BarZone zone in profile.Zones)
        {
            if (zone.Tooltip is { } zoneTip) keys.UnionWith(Template.Dependencies(zoneTip));
            foreach (IWidget widget in zone.Widgets)
                keys.UnionWith(widget.Dependencies);
        }

        return keys;
    }

    /// <summary>Whether a change to a value is worth a rebuild: some widget reads it.</summary>
    private bool Depends(string key) => _dependencies.Contains(key);

    /// <summary>The profile currently in effect.</summary>
    public BarProfile Profile
    {
        get => _profile;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            bool woke;

            lock (_gate)
            {
                if (ReferenceEquals(_profile, value)) return;
                _profile = value;
                _dependencies = DependenciesOf(value);
                woke = MarkDirty();
            }

            if (woke) Dirtied?.Invoke();
        }
    }

    /// <summary>True when the tree needs rebuilding and redrawing.</summary>
    public bool IsDirty
    {
        get { lock (_gate) return _dirty; }
    }

    /// <summary>
    /// Raised when the model becomes dirty, so a waiting loop can stop waiting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Sources publish from thread-pool timers and from the pipe, and the loop that
    /// redraws is a message loop on another thread. Without this the loop has no way
    /// to learn that anything happened except by asking, which is what it used to do -
    /// sixty-two times a second, forever, and almost always to be told nothing had.
    /// </para>
    /// <para>
    /// Raised <b>after</b> the lock is released. Every subscriber will be a wake
    /// handle, but raising an arbitrary callback while holding the lock that every
    /// publish needs is how a bar deadlocks itself on its own clock.
    /// </para>
    /// <para>
    /// Edge-triggered on the transition into dirty, not on every set. A model already
    /// dirty has already woken whoever cares, and they have not looked yet.
    /// </para>
    /// </remarks>
    public event Action? Dirtied;

    /// <summary>
    /// Marks the model dirty and returns whether that was a change.
    /// </summary>
    /// <remarks>
    /// Called with <see cref="_gate"/> held. The notification cannot be raised from
    /// here for that reason; the caller does it once it has let go.
    /// </remarks>
    private bool MarkDirty()
    {
        bool wasClean = !_dirty;
        _dirty = true;
        return wasClean;
    }

    /// <summary>Registers a source and begins listening to it.</summary>
    public void AddSource(ISource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        lock (_gate)
        {
            if (!_sources.TryAdd(source.Name, source)) return;
        }

        source.Changed += OnSourceChanged;
        source.Start();

        OnSourceChanged(source);
    }

    /// <summary>
    /// Stops every source that polls, because nothing on screen is showing them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Idempotent, so the caller may say it on every pass rather than tracking edges.
    /// A timer already stopped is stopped again for free.
    /// </para>
    /// <para>
    /// The array is taken under the lock and the sources are told outside it. Each
    /// one touches a timer, and holding a lock across that while a timer callback on
    /// another thread is trying to publish - which takes the same lock - is the shape
    /// of a deadlock.
    /// </para>
    /// </remarks>
    public void StandDown()
    {
        ISource[] sources;
        lock (_gate) sources = [.. _sources.Values];

        foreach (ISource source in sources) source.StandDown();
    }

    /// <summary>Starts every source polling again, each taking a reading at once.</summary>
    /// <remarks>Idempotent, and locked in the same way as <see cref="StandDown"/>.</remarks>
    public void StandUp()
    {
        ISource[] sources;
        lock (_gate) sources = [.. _sources.Values];

        foreach (ISource source in sources) source.StandUp();
    }

    /// <summary>
    /// Swaps the whole set of sources for a new one.
    /// </summary>
    /// <remarks>
    /// The old sources are disposed rather than dropped: each one owns a timer, so
    /// leaving them running would add a clock on every reload and the bar would slowly
    /// fill with ticking it no longer reads. Values are kept until the replacements
    /// publish, so the bar does not blank while the new sources take their first
    /// reading.
    /// </remarks>
    public void ReplaceSources(IEnumerable<ISource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        ISource[] previous;

        lock (_gate)
        {
            previous = [.. _sources.Values];
            _sources.Clear();
        }

        foreach (ISource source in previous)
        {
            source.Changed -= OnSourceChanged;
            source.Dispose();
        }

        foreach (ISource source in sources) AddSource(source);
    }

    /// <summary>Sets a value directly, for push sources driven by the host.</summary>
    public void SetValue(string name, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        bool woke;

        lock (_gate)
        {
            if (_values.TryGetValue(name, out string? existing) &&
                string.Equals(existing, value, StringComparison.Ordinal))
            {
                return;
            }

            _values[name] = value;
            woke = Depends(name) && MarkDirty();
        }

        if (woke) Dirtied?.Invoke();
    }

    /// <summary>The current value of a source.</summary>
    public string? GetValue(string name)
    {
        lock (_gate) return _values.GetValueOrDefault(name);
    }

    private void OnSourceChanged(ISource source)
    {
        bool woke;

        lock (_gate)
        {
            _values[source.Name] = source.Value;

            // Rebuild only if some widget actually depends on this source. A source
            // nothing displays - left over after a profile switch, say - must not
            // cost a redraw.
            woke = Depends(source.Name) && MarkDirty();
        }

        if (woke) Dirtied?.Invoke();
    }

    /// <summary>
    /// Builds the visual tree for the current values.
    /// </summary>
    /// <remarks>
    /// Clears the dirty flag. Pure with respect to the values, so the same values
    /// always produce the same tree.
    /// </remarks>
    public VisualNode Build()
    {
        Dictionary<string, string?> snapshot;
        BarProfile profile;

        lock (_gate)
        {
            snapshot = new Dictionary<string, string?>(_values, StringComparer.Ordinal);
            profile = _profile;
            _dirty = false;
        }

        // The root is the bar's surface. Its background, corners and border are drawn
        // by the painter like any other node's, over a frame the host clears to
        // nothing - so a translucent background is painted exactly once, rather than
        // once by the clear and again by the root, which would double its density.
        var root = new VisualNode
        {
            Id = "bar",
            Tooltip = Template.RenderTooltip(profile.Tooltip, snapshot),
            Kind = VisualKind.Container,
            Direction = FlexDirection.Row,
            Align = AlignItems.Stretch,
            Box = new BoxStyle(Padding: profile.Padding),
            Style = profile.SurfaceStyle,
        };

        foreach (BarZone zone in profile.Zones)
        {
            var container = new VisualNode
            {
                Id = zone.Id,
                Tooltip = Template.RenderTooltip(zone.Tooltip, snapshot),
                Kind = VisualKind.Container,
                Direction = FlexDirection.Row,
                Justify = zone.Justify,
                Align = AlignItems.Stretch,
                Gap = zone.Gap,
                Box = new BoxStyle(Grow: zone.Grow),
            };

            foreach (IWidget widget in zone.Widgets)
            {
                try
                {
                    container.Add(widget.Build(snapshot));
                }
                catch (Exception ex)
                {
                    // One broken widget must not blank the whole bar.
                    Log.Error(LogCategory.Wm, $"widget '{widget.Id}' failed to build", ex);
                }
            }

            // An island is drawn around something or not at all. A zone whose widgets
            // are all hidden keeps its place - a growing one still holds its neighbours
            // apart - but an empty pill with padding where the readouts were would look
            // like a rendering fault, which is why a hidden widget leaves no box either.
            if (zone.IsIsland && AnyVisible(container.Children))
            {
                container.Style = zone.Style;
                container.Box = container.Box with { Padding = Edges.Symmetric(zone.Padding, 0) };
            }

            root.Add(container);
        }

        return root;
    }

    private static bool AnyVisible(List<VisualNode> nodes)
    {
        foreach (VisualNode node in nodes)
            if (node.Visible) return true;

        return false;
    }

    /// <summary>
    /// The node a point lands on, in a bar that has been laid out.
    /// </summary>
    /// <remarks>
    /// A point in the bar's <c>inset</c> - the room above and below the widgets that
    /// lets a pill float - is read as the widget it is over. The room is there to be
    /// looked at; without this it was a strip along both edges where a workspace could
    /// not be clicked or scrolled, so the target shrank by exactly as much as the pills
    /// did.
    /// </remarks>
    public static VisualNode? HitTest(VisualNode tree, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(tree);

        int top = tree.Rect.Top + tree.Box.Padding.Top;
        int bottom = tree.Rect.Bottom - tree.Box.Padding.Bottom;

        if (bottom > top && tree.Rect.Contains(x, y)) y = Math.Clamp(y, top, bottom - 1);

        return tree.HitTest(x, y);
    }

    /// <summary>
    /// The closest highlight and tooltip can belong to different nodes: a label
    /// with its own description inside a clickable group still lights up the group.
    /// </summary>
    public static (VisualNode? Highlight, VisualNode? Tooltip) HoverAt(VisualNode tree, int x, int y)
    {
        VisualNode? highlight = null, tip = null;
        for (VisualNode? node = HitTest(tree, x, y); node is not null; node = node.Parent)
        {
            if (node.HoverStyle is not null) highlight ??= node;
            if (!string.IsNullOrWhiteSpace(node.Tooltip)) tip ??= node;
            if (highlight is not null && tip is not null) break;
        }
        return (highlight, tip);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ISource[] sources;
        lock (_gate)
        {
            sources = [.. _sources.Values];
            _sources.Clear();
        }

        foreach (ISource source in sources)
        {
            source.Changed -= OnSourceChanged;
            source.Dispose();
        }
    }
}

/// <summary>
/// Chooses which profile a bar should use.
/// </summary>
/// <param name="Profile">Profile name to apply.</param>
/// <param name="Workspace">Match when this workspace is active, or null for any.</param>
/// <param name="MonitorIndex">Match on the display at this position, or null for any.</param>
/// <param name="MonitorName">
/// Match on a display the window manager's configuration calls this, or null for any.
/// The same names a workspace's <c>monitor="..."</c> uses, so one word means one
/// screen in both halves of the file. Written as <c>monitor="dell-left"</c>; a number
/// in the same place is a position.
/// </param>
/// <param name="Context">
/// Match while the window manager holds a context of this name, or null for any. The
/// same names the <c>contexts</c> section declares, so a bar can change its shape
/// for a talk without knowing why the talk was detected - the window manager decided
/// that, from its <c>when</c> or from somebody's <c>context --set</c>, and the bar
/// only asks whether it holds.
/// </param>
public sealed record BarRule(
    string Profile,
    string? Workspace = null,
    int? MonitorIndex = null,
    string? MonitorName = null,
    string? Context = null)
{
    /// <summary>Whether this rule applies.</summary>
    /// <param name="activeWorkspace">The workspace the bar's display is showing.</param>
    /// <param name="monitorIndex">Where that display sits in the window manager's list.</param>
    /// <param name="monitorNames">
    /// What the window manager's configuration calls that display; empty when nothing
    /// does or the bar has not been told.
    /// </param>
    /// <param name="activeContexts">
    /// The contexts the window manager currently holds; empty when none do or the bar
    /// has not been told. A rule that asks for one does not match until it has been.
    /// </param>
    public bool Matches(
        string activeWorkspace,
        int monitorIndex,
        IReadOnlyList<string>? monitorNames = null,
        IReadOnlyList<string>? activeContexts = null)
    {
        if (Workspace is not null &&
            !string.Equals(Workspace, activeWorkspace, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (MonitorIndex is not null && MonitorIndex != monitorIndex) return false;

        if (MonitorName is not null && !Contains(monitorNames, MonitorName)) return false;

        if (Context is not null && !Contains(activeContexts, Context)) return false;

        return true;
    }

    private static bool Contains(IReadOnlyList<string>? names, string wanted)
    {
        if (names is null) return false;

        foreach (string name in names)
            if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }
}

/// <summary>
/// Picks a profile from the rules.
/// </summary>
/// <remarks>
/// All profiles are built up front and held in memory, so switching is a pointer
/// swap rather than a process restart. Bars are small; the alternative would make
/// every workspace switch visibly slow.
/// </remarks>
public sealed class BarProfileSelector
{
    private readonly IReadOnlyList<BarRule> _rules;
    private readonly IReadOnlyDictionary<string, BarProfile> _profiles;
    private readonly BarProfile _fallback;

    public BarProfileSelector(
        IReadOnlyDictionary<string, BarProfile> profiles,
        IReadOnlyList<BarRule> rules,
        BarProfile fallback)
    {
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
    }

    /// <summary>The profile to use, first matching rule wins.</summary>
    public BarProfile Select(
        string activeWorkspace,
        int monitorIndex,
        IReadOnlyList<string>? monitorNames = null,
        IReadOnlyList<string>? activeContexts = null)
    {
        foreach (BarRule rule in _rules)
        {
            if (!rule.Matches(activeWorkspace, monitorIndex, monitorNames, activeContexts)) continue;
            if (_profiles.TryGetValue(rule.Profile, out BarProfile? profile)) return profile;
        }

        return _fallback;
    }
}
