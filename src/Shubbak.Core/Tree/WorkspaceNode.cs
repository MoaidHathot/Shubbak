using Shubbak.Core.Layouts;

namespace Shubbak.Core.Tree;

/// <summary>
/// A workspace: a named, switchable surface belonging to exactly one monitor.
/// </summary>
/// <remarks>
/// <para>
/// A workspace <i>is</i> a <see cref="ContainerNode"/>, exactly as in i3/sway.
/// Consequences worth stating, because they remove code that other window
/// managers have to write:
/// </para>
/// <list type="bullet">
///   <item>"change the layout of this workspace" is
///   <c>workspace.Layout = ...</c> - no separate per-workspace layout table;</item>
///   <item>the layout engine recurses uniformly from the root without ever
///   special-casing the workspace level.</item>
/// </list>
/// <para>
/// <see cref="Name"/> is the identity used by keybindings and config
/// (matching GlazeWM's <c>focus --workspace 3</c>); <see cref="DisplayName"/> is
/// what the bar shows. Keeping them separate is what lets a workspace be bound to
/// <c>alt+1</c> while displaying "Firefox".
/// </para>
/// </remarks>
public sealed class WorkspaceNode : ContainerNode
{
    internal Wm.LayoutCheckpoint? Checkpoint { get; set; }

    public string? UndoOperation => Checkpoint?.Operation;
    public Guid? UndoRevision => Checkpoint?.Revision;

    public WorkspaceNode(string name, ILayout? layout = null)
        : base(layout)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
    }

    /// <summary>Stable identifier used by config and keybindings, e.g. "3" or "-".</summary>
    public string Name { get; }

    /// <summary>Human-facing label for the bar; falls back to <see cref="Name"/>.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Position in the declared order, used to sort the bar.
    /// </summary>
    /// <remarks>
    /// Config order is the order the user thinks in - alt+1 first, then alt+2 - and
    /// it must not depend on which workspace happened to be created first or which
    /// monitor a workspace currently sits on. Workspaces created on demand sort after
    /// declared ones, which is where a user expects something they never named.
    /// </remarks>
    public int SortIndex { get; set; } = int.MaxValue;

    /// <summary>What the bar should render.</summary>
    public string Label => DisplayName ?? Name;

    /// <summary>
    /// The monitor index this workspace prefers, from config
    /// (GlazeWM's <c>bind_to_monitor</c>). Null means "any".
    /// </summary>
    /// <remarks>
    /// A position in the enumeration, which Windows reorders on replug. Where the
    /// config names the display instead, <see cref="PreferredMonitorName"/> is set and
    /// this is not; the host resolves the name because only the host knows what the
    /// name means.
    /// </remarks>
    public int? PreferredMonitorIndex { get; set; }

    /// <summary>
    /// The declared <c>monitor "name"</c> this workspace lives on, from config. Null
    /// when unbound or bound by position.
    /// </summary>
    /// <remarks>
    /// Kept on the node rather than only in the config so that a query can say where a
    /// workspace <i>wants</i> to be as well as where it is - which is the question
    /// anyone asks when it is somewhere else.
    /// </remarks>
    public string? PreferredMonitorName { get; set; }

    /// <summary>
    /// True when this workspace exists only because a window was placed on it, and
    /// so should be discarded once empty.
    /// </summary>
    /// <remarks>
    /// Workspaces declared in config are not transient: an empty
    /// declared workspace must survive so that its keybinding keeps working.
    /// </remarks>
    public bool IsTransient { get; set; }

    /// <summary>The window that had focus when this workspace was last active.</summary>
    public WindowNode? LastFocused { get; set; }

    /// <summary>
    /// True when this workspace exists only to hold stashed windows.
    /// </summary>
    /// <remarks>
    /// The scratchpad is a workspace so that the tree, focus, layout and reaping all
    /// work on it unchanged - but it must never be activated or listed in the bar,
    /// or it would appear as a workspace the user did not create and cannot use.
    /// </remarks>
    public bool IsScratchpad => string.Equals(Name, "__scratchpad", StringComparison.Ordinal);

    /// <summary>True when this is the workspace currently displayed on its monitor.</summary>
    public bool IsActive => Monitor?.ActiveWorkspace == this;

    /// <summary>True when no windows are present, transitively.</summary>
    public bool HasNoWindows => !DescendantWindows().Any();

    /// <summary>True when this workspace should be reaped once it loses its windows.</summary>
    public bool ShouldReap => IsTransient && HasNoWindows && !IsActive;

    public override string ToString() =>
        $"Workspace#{Id}[{Name}{(DisplayName is null ? "" : $" \"{DisplayName}\"")}, {Count} children]";
}
