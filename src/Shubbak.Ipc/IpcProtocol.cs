using System.Text.Json.Serialization;

namespace Shubbak.Ipc;

/// <summary>
/// A request from a client to the window manager.
/// </summary>
/// <param name="Id">Correlates the response; echoed back unchanged.</param>
/// <param name="Method">What to do, e.g. <c>command</c>, <c>query</c>, <c>subscribe</c>.</param>
/// <param name="Payload">Method-specific argument.</param>
public sealed record IpcRequest(string Method, string? Payload = null, int Id = 0);

/// <summary>A reply to one request.</summary>
/// <param name="Id">The request's id.</param>
/// <param name="Ok">Whether the request succeeded.</param>
/// <param name="Data">Result, when there is one.</param>
/// <param name="Error">Why it failed.</param>
public sealed record IpcResponse(int Id, bool Ok, string? Data = null, string? Error = null);

/// <summary>
/// A pushed notification, sent to clients that subscribed.
/// </summary>
/// <param name="Topic">Event topic, e.g. <c>window.focused</c>.</param>
/// <param name="Data">Event payload as JSON.</param>
public sealed record IpcEvent(string Topic, string Data);

/// <summary>
/// The connection a request came over, for a handler that needs to know.
/// </summary>
/// <param name="ConnectionId">
/// Names this connection for its lifetime and never names another; see
/// <c>IpcServer.ClientDisconnected</c>.
/// </param>
/// <param name="PipeHandle">
/// The server's end of the pipe while connected, or zero. Handed out so the host can
/// ask Windows which process is on the other side; this assembly has no Win32 in it and
/// does not interpret the handle.
/// </param>
public readonly record struct IpcClientInfo(long ConnectionId, nint PipeHandle);

/// <summary>A window as described to clients.</summary>
public sealed record WindowInfo(
    long Id,
    long Handle,
    string Title,
    string ClassName,
    string ProcessName,
    string State,
    bool Focused,
    int X,
    int Y,
    int Width,
    int Height,

    // Whether the application has taken the window full-screen itself. Not a State:
    // the window is still tiled or floating in the tree and is put back the moment the
    // application lets go. Appended and optional, so the protocol version stays where
    // it is and an older client simply never sees it.
    bool NativeFullscreen = false);

/// <summary>A workspace as described to clients.</summary>
/// <remarks>
/// <c>Active</c> and <c>Focused</c> are not the same thing. Active is true for the
/// displayed workspace of every monitor at once; focused is true for exactly one.
/// A bar that only receives the first has to mark them all identically, which is
/// wrong the moment there is more than one display.
/// </remarks>
public sealed record WorkspaceInfo(
    long Id,
    string Name,
    string DisplayName,
    bool Active,
    bool HasWindows,
    string Monitor,
    string Layout,
    int WindowCount,
    int SortIndex,
    int MonitorIndex,
    bool Focused = false);

/// <summary>A monitor as described to clients.</summary>
public sealed record MonitorInfoDto(
    long Id,
    string DeviceId,
    bool Primary,
    uint Dpi,
    int X,
    int Y,
    int Width,
    int Height,
    string? ActiveWorkspace,

    // What the display is, as opposed to where. Appended and optional, so the protocol
    // version stays where it is. FriendlyName is the EDID name and is not unique - two
    // of the same model report the same one - so DevicePath is the identity that
    // survives replug and renumbering. Internal is null until the daemon has asked.
    string? FriendlyName = null,
    string? DevicePath = null,
    bool? Internal = null,

    // What the configuration calls it: every declared `monitor "name"` this display
    // satisfies. Null when the daemon has not said, empty when nothing names it.
    IReadOnlyList<string>? Names = null);

/// <summary>
/// A window on the desktop, managed or not.
/// </summary>
/// <remarks>
/// <para>
/// Wider than <see cref="WindowInfo"/> because it answers a different question.
/// <c>WindowInfo</c> describes a node in the tree; this describes anything with a
/// top-level window, including the ones Shubbak has decided not to manage and the
/// ones it has never seen. Those are the interesting cases: a window is most likely
/// to be lost precisely when the window manager is not arranging it.
/// </para>
/// <para>
/// The tree-derived fields are null or false for a window that is not in the tree.
/// That is not missing data - there genuinely is no workspace for a window nobody
/// manages - and a client should read <see cref="Managed"/> before the rest.
/// </para>
/// </remarks>
/// <param name="Handle">Native window handle.</param>
/// <param name="Title">Window title at the time of the query.</param>
/// <param name="ClassName">Win32 window class.</param>
/// <param name="ProcessName">Owning executable, without extension.</param>
/// <param name="ProcessId">Owning process id.</param>
/// <param name="Elevated">Whether the owner runs above Shubbak's integrity level.</param>
/// <param name="Managed">Whether Shubbak has this window in its tree.</param>
/// <param name="ExclusionReason">Why it is not managed; null when it is.</param>
/// <param name="State">Tree state, when managed.</param>
/// <param name="Concealment">How the window is currently hidden: none, cloaked, hidden or minimised.</param>
/// <param name="Workspace">Owning workspace name, when managed.</param>
/// <param name="WorkspaceDisplayed">Whether that workspace is the one its monitor is showing.</param>
/// <param name="Monitor">Device id of the owning monitor, when managed.</param>
/// <param name="Sticky">Whether the window follows the user to every workspace.</param>
/// <param name="Focused">Whether this is the focused window.</param>
/// <param name="FocusSequence">Higher is more recently focused; zero means never.</param>
/// <param name="Scratchpad">
/// The scratchpad slot holding this window, when one is. Null for everything else.
/// </param>
/// <param name="Tags">
/// Every workspace this window is a member of, including the one it sits on.
/// </param>
/// <param name="ExclusionSummary">
/// The same answer as <paramref name="ExclusionReason"/> in a few words, for a client
/// with one clipped line rather than a paragraph. Null exactly when that is.
/// </param>
/// <param name="Manageable">
/// The filter's own verdict, before rules and before the tree. Null from a daemon that
/// predates the field.
/// </param>
/// <param name="Overridable">
/// Whether a <c>manage</c> rule could overturn a verdict of no. True for the filter's
/// heuristics, false for its facts, null when the verdict was yes or from a daemon that
/// predates the field.
/// </param>
/// <param name="Management">The current override and the actual management decision, when known.</param>
public sealed record WindowCandidate(
    long Handle,
    string Title,
    string ClassName,
    string ProcessName,
    int ProcessId,
    bool Elevated,
    bool Managed,
    string? ExclusionReason,
    string? State,
    string Concealment,
    string? Workspace,
    bool WorkspaceDisplayed,
    string? Monitor,
    bool Sticky,
    bool Focused,
    long FocusSequence,

    // Added after the fact, and optional, so the protocol version stays where it is -
    // an older client simply never sees them. A window in a scratchpad is retrieved by
    // naming its slot, and a tagged window relocates to whichever of its workspaces
    // was activated last; without either, a client can tell that a window is behaving
    // oddly and not why.
    string? Scratchpad = null,
    IReadOnlyList<string>? Tags = null,
    string? ExclusionSummary = null,

    // The filter's verdict, and whether a rule may overturn it. Appended and optional
    // for the same reason as the three above: a client composing a `manage` rule
    // needs to know whether the rule would do anything.
    bool? Manageable = null,
    bool? Overridable = null,
    WindowManagementInfo? Management = null);

/// <summary>The choice for this window and why it is or is not managed.</summary>
/// <param name="Mode">The per-window choice: default, managed, or unmanaged.</param>
/// <param name="Reason">The decision in full, for inspection.</param>
/// <param name="Summary">The same decision in a few words, for a list.</param>
/// <param name="Rule">
/// The rule that actually excluded the window. Recorded when it ran, so a later
/// title change does not erase the explanation. Null for manual releases and filters.
/// </param>
public sealed record WindowManagementInfo(string Mode, string Reason, string Summary, RuleReport? Rule = null);

/// <summary>A command verb, as described to clients.</summary>
/// <remarks>
/// Lets a client offer the command set without hard-coding it, which is what stops a
/// palette or a completion script drifting out of step every time a verb is added.
/// </remarks>
public sealed record CommandInfo(
    string Verb,
    string Summary,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<string> Aliases);

/// <summary>A keybinding, as described to clients.</summary>
/// <param name="Key">The chord, as written in the config.</param>
/// <param name="Mode">The binding mode it belongs to; null for the default bindings.</param>
/// <param name="Commands">The commands it runs, in order.</param>
/// <param name="RepeatsOnHold">Whether holding the key repeats the commands.</param>
public sealed record BindingInfo(
    string Key,
    string? Mode,
    IReadOnlyList<string> Commands,
    bool RepeatsOnHold)
{
    public string? Context { get; init; }
}

/// <summary>One labelled observation in a read-only, on-demand inspection.</summary>
public sealed record InspectionLine(string Label, string Value);

public sealed record InspectionReport(IReadOnlyList<InspectionLine> Lines)
{
    public const string ShortcutMethod = "explain-key";
    public const string RuleMethod = "preview-rule";
}

/// <summary>
/// Everything Shubbak knows about one window, as <c>inspect</c> answers it.
/// </summary>
/// <remarks>
/// <para>
/// Structured rather than prose. The report began as text built for a terminal, laid
/// out in columns padded with spaces, and that was fine while the command line was
/// the only thing asking - but the palette shows the same report as rows, and to do
/// that it had to split the text back apart at the padding. The daemon's choice of
/// whitespace had quietly become an interface for another process, with nothing
/// anywhere testing it: widen a column and the palette's labels silently stop being
/// labels.
/// </para>
/// <para>
/// So the fields are the contract and the prose is a rendering of it. The command
/// line formats this back into the same columns it always printed, which is now the
/// only place that layout is decided.
/// </para>
/// </remarks>
/// <param name="Handle">Native window handle.</param>
/// <param name="Title">Window title.</param>
/// <param name="ClassName">Win32 window class.</param>
/// <param name="ProcessName">Owning executable, without extension.</param>
/// <param name="ProcessPath">Full path, or null when it cannot be read - usually elevation.</param>
/// <param name="X">Left edge, in virtual-desktop pixels.</param>
/// <param name="Y">Top edge, in virtual-desktop pixels.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Style">WS_* bits.</param>
/// <param name="ExStyle">WS_EX_* bits.</param>
/// <param name="Visible">What <c>IsWindowVisible</c> reports.</param>
/// <param name="Cloaked">The DWM cloak state.</param>
/// <param name="Minimised">Whether the window is minimised.</param>
/// <param name="Manageable">The filter's verdict.</param>
/// <param name="Verdict">That verdict in a sentence, whichever way it went.</param>
/// <param name="VerdictSummary">The same in a few words, for a list rather than a report.</param>
/// <param name="Managed">Whether the window is in the tree right now.</param>
/// <param name="ExcludedByRule">Whether a rule excluded it. Older daemons also counted manual releases.</param>
/// <param name="Node">What the tree knows, when it is managed. Null when it is not.</param>
/// <param name="Rules">Every configured rule, and whether it matched this window.</param>
/// <param name="Apps">Every configured app definition, and why it did not match.</param>
/// <param name="Overridable">
/// Whether a <c>manage</c> rule could overturn the verdict, when the verdict is no.
/// Appended and optional. True for the filter's heuristics and false for its facts;
/// null when the window is manageable anyway, or from a daemon that predates the field.
/// </param>
/// <param name="Management">The current override and the actual management decision, when known.</param>
public sealed record WindowReport(
    long Handle,
    string Title,
    string ClassName,
    string ProcessName,
    string? ProcessPath,
    int X,
    int Y,
    int Width,
    int Height,
    uint Style,
    uint ExStyle,
    bool Visible,
    string Cloaked,
    bool Minimised,
    bool Manageable,
    string Verdict,
    string VerdictSummary,
    bool Managed,
    bool ExcludedByRule,
    ManagedWindowReport? Node,
    IReadOnlyList<RuleReport> Rules,
    IReadOnlyList<AppReport> Apps,
    bool? Overridable = null,
    WindowManagementInfo? Management = null);

/// <summary>What the tree knows about a window it manages.</summary>
/// <param name="Id">Node id, as the tree numbers it.</param>
/// <param name="State">Tiling, floating, fullscreen, minimised and so on.</param>
/// <param name="Workspace">The workspace it sits on.</param>
/// <param name="Focused">Whether it is the focused window.</param>
/// <param name="Sticky">Whether it follows the user to every workspace on its monitor.</param>
/// <param name="Tags">
/// The other workspaces it is a member of. Empty when it stays where it is put - which
/// is the ordinary case, and the one worth being able to tell apart at a glance.
/// </param>
/// <param name="Scratchpad">The slot holding it, when one is.</param>
public sealed record ManagedWindowReport(
    long Id,
    string State,
    string Workspace,
    bool Focused,
    bool Sticky,
    IReadOnlyList<string> Tags,
    string? Scratchpad);

/// <summary>One configured rule, and whether it matched.</summary>
/// <param name="Name">The rule's name, as written in the config.</param>
/// <param name="Line">Where it is written, so it can be found and edited.</param>
/// <param name="Matched">Whether this window satisfies it.</param>
/// <param name="Does">
/// The verbs its <c>do</c> block runs, by name. Appended and optional. A client
/// deciding whether to offer "ignore this window" needs to know that a matching rule
/// already does, and one offering to remove a rule needs to say what it would stop.
/// </param>
/// <param name="Trigger">
/// When it runs: <c>manage</c>, <c>title-change</c> or <c>focus</c>. Appended and
/// optional.
/// </param>
public sealed record RuleReport(
    string Name,
    int Line,
    bool Matched,
    IReadOnlyList<string>? Does = null,
    string? Trigger = null);

/// <summary>
/// One configured rule, as <c>query rules</c> lists them.
/// </summary>
/// <param name="Name">The rule's name, or the one the loader gave it.</param>
/// <param name="Line">Where it is written.</param>
/// <param name="Trigger">When it runs.</param>
/// <param name="Does">The verbs its <c>do</c> block runs, by name.</param>
/// <param name="Context">The context it belongs to, or null for a rule that always applies.</param>
public sealed record RuleInfo(
    string Name,
    int Line,
    string Trigger,
    IReadOnlyList<string> Does,
    string? Context);

/// <summary>
/// A request to add rules to the configuration file, over <c>add-rule</c>.
/// </summary>
/// <remarks>
/// The text is the rule as the client showed it, so what the user read is what lands
/// in the file. The daemon appends it as a block of its own and reloads; see
/// <c>ConfigEditor</c> for what it refuses.
/// </remarks>
/// <param name="Kdl">A <c>rules { }</c> block, or bare <c>rule</c> nodes.</param>
/// <param name="Handle">
/// The window the rule was written for, if any, so the answer can say what the reload
/// did to it.
/// </param>
/// <param name="Source">Who is asking, for the comment above the block and the log.</param>
public sealed record RuleAddition(string Kdl, long? Handle = null, string? Source = null);

/// <summary>
/// A request to remove one rule from the configuration file, over <c>remove-rule</c>.
/// </summary>
/// <remarks>
/// Named and placed as a report described it, and refused when the two no longer
/// agree: the file may have been edited since the report was taken.
/// </remarks>
/// <param name="Name">The rule's name, as <see cref="RuleReport.Name"/> gave it.</param>
/// <param name="Line">The line it begins on, as <see cref="RuleReport.Line"/> gave it.</param>
/// <param name="Handle">The window concerned, if any, for the outcome.</param>
public sealed record RuleRemoval(string Name, int Line, long? Handle = null);

/// <summary>
/// A window's icon, as pixels, over <c>window-icon</c>.
/// </summary>
/// <remarks>
/// <para>
/// Pixels rather than a handle, because an icon handle is a resource of the process
/// that asked for it and means nothing across a pipe. The daemon asks the window for
/// its icon on the client's behalf - the window itself first, then its class, then
/// the executable's own - and hands back the bitmap, so a client never has to send
/// a message to a window that may be hung and never has to know which of the three
/// answered.
/// </para>
/// <para>
/// The request is the window handle as a decimal number, optionally followed by a
/// space and the size the client means to draw at, which is a hint about which of an
/// icon's sizes to prefer rather than a promise: the pixels come at whatever size the
/// window supplied, and the client scales. Rows are top-down, each pixel four bytes
/// blue-green-red-alpha with the colour premultiplied by the alpha, which is what
/// a compositor consumes directly. Base64, because the protocol is JSON text.
/// </para>
/// </remarks>
/// <param name="Handle">The window asked about.</param>
/// <param name="Width">Pixels across.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="Pixels">The bitmap: base64 of <c>Width * Height * 4</c> bytes.</param>
/// <param name="Source">
/// Where the icon came from: <c>window</c>, <c>class</c> or <c>file</c>. For a client
/// that wants to prefer one over another, and for anyone debugging why a window shows
/// the icon it does.
/// </param>
public sealed record WindowIcon(long Handle, int Width, int Height, string Pixels, string Source)
{
    /// <summary>The pipe method that answers with one of these.</summary>
    public const string Method = "window-icon";

    /// <summary>Bytes per pixel in <see cref="Pixels"/>.</summary>
    public const int BytesPerPixel = 4;

    /// <summary>The bitmap decoded, or null if the record does not describe one.</summary>
    public byte[]? Decode()
    {
        if (Width <= 0 || Height <= 0 || string.IsNullOrEmpty(Pixels)) return null;

        try
        {
            byte[] bytes = Convert.FromBase64String(Pixels);
            return bytes.Length % BytesPerPixel == 0 && bytes.Length / BytesPerPixel == (long)Width * Height ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// What adding or removing a rule did.
/// </summary>
/// <param name="Path">The file that was edited.</param>
/// <param name="Line">Where the rule begins - or began - in it.</param>
/// <param name="Names">The rules concerned, as a report names them.</param>
/// <param name="RuleText">
/// The rule, without surrounding indentation: what was added, or what was removed and
/// could be put back with <c>add-rule</c>.
/// </param>
/// <param name="Reloaded">
/// Whether the new file is now the running configuration. False when the reload was
/// refused, which the daemon guards against by validating first and which can still
/// happen if the file changed underneath it.
/// </param>
/// <param name="Outcome">
/// What happened to the window, in a sentence, when a handle was given and the daemon
/// could tell: released, adopted, or unchanged. Null otherwise.
/// </param>
public sealed record RuleChange(
    string Path,
    int Line,
    IReadOnlyList<string> Names,
    string RuleText,
    bool Reloaded,
    string? Outcome);

/// <summary>One configured app definition, and why it did not match.</summary>
/// <remarks>
/// The failing matchers are what turns "my rule does not fire" into a one-glance
/// diagnosis: the rule is usually fine and the app definition is what missed.
/// </remarks>
/// <param name="Name">The app's name, as referenced by rules.</param>
/// <param name="Matched">Whether every matcher held.</param>
/// <param name="FailedMatchers">The ones that did not, written as they are in the config.</param>
public sealed record AppReport(
    string Name,
    bool Matched,
    IReadOnlyList<string> FailedMatchers);

/// <summary>
/// One saved arrangement, as <c>query arrangements</c> lists them.
/// </summary>
/// <param name="Name">What it is called.</param>
/// <param name="Workspace">The workspace it was recorded from.</param>
/// <param name="Windows">How many windows it records.</param>
/// <param name="SavedAtUnixMs">When it was recorded, in milliseconds since the Unix epoch, like every other time on the wire.</param>
public sealed record ArrangementInfo(string Name, string Workspace, int Windows, long SavedAtUnixMs);

/// <summary>
/// The configuration file the window manager is running, as <c>query config-path</c>
/// reports it.
/// </summary>
/// <remarks>
/// <para>
/// The daemon's answer rather than the client's guess. Every program resolves the
/// same search order, so they agree - until the daemon is started with
/// <c>--config</c>, after which the file in effect is one the search order never
/// finds. A client that wants the file the window manager is actually reading asks
/// for it here; the palette's "open the config" and the bar's reload both should.
/// </para>
/// <para>
/// <see cref="Stale"/> is the one thing about the file only the daemon can say: the
/// file on disk is not what was last loaded. That is the state after a save with
/// <c>reload-on-save</c> off, and after a reload the daemon refused because the file
/// had errors - which a client reading the same file cannot otherwise tell from a
/// reload that landed.
/// </para>
/// </remarks>
/// <param name="Path">The file, or null when the window manager is running on defaults.</param>
/// <param name="Stale">Whether the file has changed since the daemon last loaded it.</param>
public sealed record ConfigFileInfo(string? Path, bool Stale);

/// <summary>
/// One context, as <c>query contexts</c> and <c>shubbak contexts</c> describe it: whether
/// it holds, why, and who decided.
/// </summary>
/// <remarks>
/// The answer to "why is this context on" or "why is it not", which is the question
/// anybody asks the first time a context does not do what they expected. Every
/// condition is listed with whether it holds and what it saw, so the answer is in the
/// report rather than in a debugger.
/// </remarks>
/// <param name="Name">The context, as the config names it.</param>
/// <param name="Active">Whether it holds now.</param>
/// <param name="Source"><c>detected</c> when its conditions decided, <c>pinned</c> when a command did.</param>
/// <param name="External">Whether it has no conditions, so only a command can set it.</param>
/// <param name="Reason">One line saying what decided it.</param>
/// <param name="Pin"><c>set</c>, <c>clear</c>, or null when its conditions are in charge.</param>
/// <param name="SetBy">Who pinned it: a process and pid, or "a keybinding or rule".</param>
/// <param name="SetAgoMs">How long ago the pin was made.</param>
/// <param name="ExpiresInMs">How long until a pin with a time-to-live comes off, or null.</param>
/// <param name="Leased">Whether the pin comes off when the connection that made it closes.</param>
/// <param name="LingerRemainingMs">
/// How long an active context whose conditions have stopped holding has before it lets
/// go, or null when it is not lingering.
/// </param>
/// <param name="When">Each block of conditions, with whether it holds.</param>
/// <param name="Effects">Short descriptions of what the context changes while it holds.</param>
public sealed record ContextReport(
    string Name,
    bool Active,
    string Source,
    bool External,
    string Reason,
    string? Pin,
    string? SetBy,
    long? SetAgoMs,
    long? ExpiresInMs,
    bool Leased,
    long? LingerRemainingMs,
    IReadOnlyList<WhenReport> When,
    IReadOnlyList<string> Effects);

/// <summary>One <c>when</c> block: it holds when every condition in it does.</summary>
public sealed record WhenReport(bool Holds, IReadOnlyList<ConditionReport> Conditions);

/// <summary>One condition, as written, with what it saw.</summary>
public sealed record ConditionReport(string Text, bool Holds, string Detail);

/// <summary>The whole state, for a bar that has just connected.</summary>
public sealed record StateSnapshot(
    IReadOnlyList<MonitorInfoDto> Monitors,
    IReadOnlyList<WorkspaceInfo> Workspaces,
    IReadOnlyList<WindowInfo> Windows,
    WindowInfo? FocusedWindow,
    string? BindingMode,
    bool Paused,

    // Appended and optional, so the protocol version stays where it is and an older
    // client simply never sees it. Distinct from Paused: paused means windows are not
    // being rearranged, suspended means the keyboard hook has been let go of - and a
    // client showing "everything is fine" while keys do nothing is the reason this is
    // worth reporting at all.
    bool Suspended = false,

    // The session around the window manager, for a client that connected between two
    // wm.environment events. Same appended-and-optional rule. Activity is a wire name
    // - "ordinary", "presenting", "fullscreen-app" and so on - rather than a number, so
    // a client written against the event stream reads the same word in both places;
    // null means the daemon has not asked yet.
    bool RemoteSession = false,
    string? Activity = null,

    // The contexts that hold right now, in declaration order. Null from a daemon that
    // predates contexts, empty when none hold.
    IReadOnlyList<string>? Contexts = null);

/// <summary>One coherent palette read, with desktop discovery performed off the daemon loop.</summary>
public sealed record PaletteSnapshot(
    StateSnapshot State,
    IReadOnlyList<WindowCandidate> Windows,
    IReadOnlyList<WindowCandidate> Skipped,
    IReadOnlyList<CommandInfo> Commands,
    IReadOnlyList<string> Layouts,
    IReadOnlyList<BindingInfo> Bindings,
    IReadOnlyList<ContextReport> Contexts,
    IReadOnlyList<ArrangementInfo> Arrangements)
{
    public string? UndoOperation { get; init; }
    public Guid? UndoRevision { get; init; }
    public IReadOnlyList<BindingInfo>? ContextBindings { get; init; }
}

/// <summary>
/// Source-generated JSON serialisation for the IPC protocol.
/// </summary>
/// <remarks>
/// Source generation rather than reflection is required, not merely preferred:
/// ADR 0001 constraint 6 forbids reflection-based serialisation, because it is the
/// single most common cause of NativeAOT failures and would cost the "zero IL
/// warnings" property the whole project depends on.
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(IpcEvent))]
[JsonSerializable(typeof(WindowInfo))]
[JsonSerializable(typeof(WorkspaceInfo))]
[JsonSerializable(typeof(MonitorInfoDto))]
[JsonSerializable(typeof(WindowCandidate))]
[JsonSerializable(typeof(CommandInfo))]
[JsonSerializable(typeof(BindingInfo))]
[JsonSerializable(typeof(StateSnapshot))]
[JsonSerializable(typeof(PaletteSnapshot))]
[JsonSerializable(typeof(WindowReport))]
[JsonSerializable(typeof(InspectionReport))]
[JsonSerializable(typeof(ManagedWindowReport))]
[JsonSerializable(typeof(RuleReport))]
[JsonSerializable(typeof(AppReport))]
[JsonSerializable(typeof(RuleInfo))]
[JsonSerializable(typeof(IReadOnlyList<RuleInfo>))]
[JsonSerializable(typeof(RuleAddition))]
[JsonSerializable(typeof(RuleRemoval))]
[JsonSerializable(typeof(RuleChange))]
[JsonSerializable(typeof(WindowIcon))]
[JsonSerializable(typeof(ContextReport))]
[JsonSerializable(typeof(WhenReport))]
[JsonSerializable(typeof(ConditionReport))]
[JsonSerializable(typeof(IReadOnlyList<ContextReport>))]
[JsonSerializable(typeof(IReadOnlyList<ArrangementInfo>))]
[JsonSerializable(typeof(ConfigFileInfo))]
[JsonSerializable(typeof(IReadOnlyList<WindowInfo>))]
[JsonSerializable(typeof(IReadOnlyList<WorkspaceInfo>))]
[JsonSerializable(typeof(IReadOnlyList<MonitorInfoDto>))]
[JsonSerializable(typeof(IReadOnlyList<WindowCandidate>))]
[JsonSerializable(typeof(IReadOnlyList<CommandInfo>))]
[JsonSerializable(typeof(IReadOnlyList<BindingInfo>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
public sealed partial class IpcJsonContext : JsonSerializerContext;

/// <summary>Shared protocol constants.</summary>
public static class IpcProtocol
{
    /// <summary>
    /// The named pipe both ends use.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Per-user rather than global, so two people logged into the same machine each
    /// drive their own window manager rather than fighting over one.
    /// </para>
    /// <para>
    /// Identified by the account's SID and not its name. Two accounts called
    /// <c>alice</c> in different domains share a name and nothing else, and would have
    /// collided; lower-casing a name also carries the Turkish-I problem, where a
    /// user called <c>ALICE</c> resolves differently depending on the machine's
    /// culture. The name is kept as a suffix so the pipe is still recognisable in
    /// Process Explorer.
    /// </para>
    /// <para>
    /// The version is part of the name deliberately. Adding or removing a method
    /// degrades gracefully, but changing a payload does not - System.Text.Json ignores
    /// members it does not know and leaves missing ones at their default, so an old
    /// bar against a new window manager misreads the state rather than failing. A
    /// version in the name turns that into "no window manager is running", which is
    /// wrong in a way anyone can act on.
    /// </para>
    /// </remarks>
    public static string PipeName { get; } = BuildPipeName();

    /// <summary>
    /// The wire format both ends must agree on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Raise this whenever a payload changes shape - a renamed field, a removed one,
    /// or a meaning that no longer matches the name. Adding an optional field with a
    /// sensible default does not need it.
    /// </para>
    /// <para>
    /// Raised to 2 when <c>inspect</c> began answering with a <see cref="WindowReport"/>
    /// rather than the printed text of one. That is a meaning that no longer matches
    /// the name, which is exactly the case above: a client expecting prose would have
    /// received JSON and shown it verbatim. Refusing to connect is the failure anybody
    /// can act on.
    /// </para>
    /// </remarks>
    public const int ProtocolVersion = 2;

    /// <summary>
    /// Who this process is running as, for scoping a name to one desktop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The SID rather than the user name. A name can differ in case, can be duplicated
    /// across a domain and a local account, and is not a stable identifier; the SID is
    /// what Windows itself means by "this account".
    /// </para>
    /// <para>
    /// Computed on first use rather than in a field initialiser, deliberately. Static
    /// initialisers run in the order they are written, and both the pipe name and the
    /// mutex names are themselves initialisers that need this one - so a field would
    /// make the declaration order of three members load-bearing, and reading it too
    /// early yields null rather than an error. That is not hypothetical: it produced a
    /// pipe called <c>shubbak-v2-</c>, scoped to no account at all, and every process
    /// on the machine would have shared it.
    /// </para>
    /// </remarks>
    private static string Account => s_account ??= BuildAccount();

    private static string? s_account;

    /// <summary>The account alone, before any instance suffix; see <see cref="BaseAccount"/>.</summary>
    private static string? s_baseAccount;

    private static string BaseAccount => s_baseAccount ??= BuildBaseAccount();

    /// <summary>
    /// The variable that gives a second, separate Shubbak its own pipe, mutexes and
    /// stop events beside the account's: a short name, appended to every one of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For the test that starts the real window manager, and for nobody else in the
    /// ordinary way. Every name here is scoped to the account so that two accounts do
    /// not collide; this scopes further, so that two sets of processes under one
    /// account do not. A daemon started with <c>SHUBBAK_INSTANCE=e2e</c> listens on
    /// <c>shubbak-v2-&lt;SID&gt;-e2e</c>, holds <c>Local\shubbak-wm-&lt;SID&gt;-e2e</c>,
    /// and is found by a command line started with the same variable and by no other.
    /// </para>
    /// <para>
    /// Read once with the account, so the suffix cannot change under a running
    /// process. Letters, digits, dot and dash only, up to thirty-two of them; anything
    /// else is ignored rather than put into a kernel object name.
    /// </para>
    /// </remarks>
    public const string InstanceVariable = "SHUBBAK_INSTANCE";

    /// <summary>
    /// The pipe a process started with <see cref="InstanceVariable"/> set to
    /// <paramref name="instance"/> listens on, worked out by a process that was not -
    /// the test that started it, which then connects to it.
    /// </summary>
    public static string PipeNameForInstance(string instance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instance);
        return $"shubbak-v{ProtocolVersion}-{BaseAccount}-{instance}";
    }

    private static string BuildPipeName() => $"shubbak-v{ProtocolVersion}-{Account}";

    private static string BuildAccount() =>
        Instance() is { } instance ? $"{BaseAccount}-{instance}" : BaseAccount;

    private static string BuildBaseAccount()
    {
        string account = Environment.UserName;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();

                if (identity.User is { } sid) account = sid.Value;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Falling back to the name is worse but still works on one machine
                // with one account, which is every ordinary case.
            }
        }

        return account;
    }

    /// <summary>The instance suffix from the environment, or null for the account's own names.</summary>
    private static string? Instance()
    {
        string? wanted = Environment.GetEnvironmentVariable(InstanceVariable);

        if (string.IsNullOrWhiteSpace(wanted)) return null;

        wanted = wanted.Trim();

        foreach (char c in wanted)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')) return null;
        }

        return wanted.Length <= 32 ? wanted : null;
    }

    /// <summary>
    /// The name of the mutex that decides which process is <em>the</em> window manager.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Scoped per account, and for the same reason the pipe is: one window manager per
    /// logged-in account, not one per machine. Two people signed in at once each get
    /// their own desktop and must each get their own daemon.
    /// </para>
    /// <para>
    /// <c>Local\</c> rather than <c>Global\</c>. The session-local namespace is what
    /// matches "per desktop", needs no privilege, and cannot be squatted by another
    /// session. The account is in the name as well, because a single session can host
    /// more than one account once <c>runas</c> is involved.
    /// </para>
    /// </remarks>
    public static string InstanceMutexName { get; } = InstanceMutexNameFor("wm");

    /// <summary>
    /// The mutex that decides which process is <em>the</em> one of its kind.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately <em>not</em> versioned, which is the one way it differs from
    /// <see cref="PipeName"/>. The pipe carries a version so that two builds which
    /// cannot understand each other fail to connect; this answers a different question,
    /// and the answer does not depend on what the two can say to one another. Two window
    /// managers fight over the same desktop, and two bars reserve the same strip of
    /// screen twice, whether or not they speak the same protocol.
    /// </para>
    /// <para>
    /// It used to be the pipe name with <c>Local\</c> in front, which meant raising the
    /// protocol version quietly opened the hole the mutex exists to close: a daemon on
    /// the old version held a different name from one on the new, so both could run.
    /// That is precisely the pairing a person working on Shubbak produces all day - an
    /// installed copy running while a build from source is started.
    /// </para>
    /// </remarks>
    /// <param name="component">Which program is being counted: <c>wm</c>, <c>taj</c>, <c>dalil</c>, <c>ayn</c>.</param>
    public static string InstanceMutexNameFor(string component) =>
        $@"Local\shubbak-{component}-{Account}";

    /// <summary>
    /// The name of the event a windowless component waits on to be told to leave.
    /// </summary>
    /// <remarks>
    /// The bar and the palette are stopped by closing their windows, which the CLI
    /// does with <c>WM_CLOSE</c>. A component with no window has nothing to close, so
    /// it holds a named event open instead and <c>shubbak &lt;component&gt;-exit</c>
    /// sets it. Per account and unversioned for the same reasons as the mutex, and
    /// named after it so the two are found together.
    /// </remarks>
    public static string StopEventNameFor(string component) =>
        $@"Local\shubbak-{component}-stop-{Account}";

    /// <summary>Messages are newline-delimited JSON.</summary>
    public const char MessageTerminator = '\n';

    /// <summary>
    /// Told to a client whose backlog was dropped, so it re-reads the world.
    /// </summary>
    /// <remarks>
    /// A client mirroring state cannot notice events that never arrived. Without this
    /// it carries on showing whatever it last heard about - wrong, and confident -
    /// until something unrelated corrects it.
    /// </remarks>
    public const string ResyncTopic = "wm.resync";

    /// <summary>
    /// Told to every client as the window manager exits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A bar launched by the window manager should go when it does. Without being
    /// told, the only signal is the pipe closing - which is indistinguishable from the
    /// window manager being restarted, so a client cannot act on it immediately
    /// without dying every time the daemon is reloaded.
    /// </para>
    /// <para>
    /// The payload says how much is leaving: see <see cref="ShutdownNotice"/>. A
    /// plain exit takes the window manager alone, and the palette and the watcher
    /// stay for its return; <c>exit-all</c> says so, and they go with it.
    /// </para>
    /// <para>
    /// Best-effort, deliberately. Publishing enqueues to each client's outbox, and
    /// the server gives the writers a bounded moment - a quarter of a second - on the
    /// way out rather than waiting on them, so a client that has stopped reading may
    /// miss it. Clients must therefore still cope with the pipe simply going away;
    /// this only makes the common case prompt rather than making it certain.
    /// </para>
    /// </remarks>
    public const string ShutdownTopic = "wm.shutdown";

    /// <summary>
    /// A named gesture the user asked for, which the window manager does not
    /// interpret.
    /// </summary>
    /// <remarks>
    /// Raised by the <c>signal</c> command. The window manager carries the name and
    /// nothing else; whichever client is subscribed decides what it means. That is
    /// what lets user interface live outside the daemon without the daemon growing a
    /// command per program that might be listening.
    /// </remarks>
    public const string SignalTopic = "signal";

    /// <summary>
    /// The one signal name that is a convention between clients rather than one
    /// program's own: <c>signal "announce"</c> asks every program that publishes
    /// values over signals to send them again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A signal is fire-and-forget and the window manager keeps none of it, so a
    /// program that started after a value was last sent - the bar, after a restart of
    /// its own - would show nothing until the value next changed, which for a battery
    /// percentage is minutes and for the name of the default speaker may be never. The
    /// bar raises this when it connects with a <c>signal</c> source in its file, and
    /// again on a reload; a publisher that hears it repeats what it last said. The
    /// window manager carries the word without reading it, like every other signal.
    /// </para>
    /// <para>
    /// Here rather than in either program, because a convention two programs must
    /// spell identically wants one spelling - and because a script that publishes a
    /// value of its own is invited to honour it too, so the name is documented with
    /// the protocol.
    /// </para>
    /// </remarks>
    public const string AnnounceSignal = "announce";

    /// <summary>
    /// Every topic the window manager publishes.
    /// </summary>
    /// <remarks>
    /// Held here so both ends agree, and so a subscription can be checked. Subscribing
    /// to anything at all was accepted, which meant a bar author who wrote
    /// <c>window.focus</c> for <c>window.focused</c> was told it had worked and then
    /// heard nothing for the life of the process.
    /// </remarks>
    public static readonly IReadOnlySet<string> Topics = new HashSet<string>(StringComparer.Ordinal)
    {
        "window.managed",
        "window.unmanaged",
        "window.focused",
        "window.title_changed",
        "window.state_changed",
        "window.native_fullscreen",
        "window.tags_changed",
        "window.moved",
        "workspace.activated",
        "workspace.created",
        "workspace.destroyed",
        "workspace.moved",
        "layout.changed",
        "gaps.changed",
        "container.resized",
        "monitor.added",
        "monitor.removed",
        "monitor.changed",
        "binding_mode.changed",
        "binding.fired",
        "command.rejected",
        "config.reloaded",
        "wm.paused",
        "wm.suspended",
        "wm.environment",
        "context.changed",
        "arrangement.restored",
        SignalTopic,
        ShutdownTopic,
        ResyncTopic,
    };

    /// <summary>
    /// The longest request the server will read, in UTF-8 bytes. Diagnostics and icon replies can be larger.
    /// </summary>
    /// <remarks>
    /// A reader that waits for a newline will wait for one that never comes, growing
    /// its buffer until the process dies. A window tree serialises to a few tens of
    /// kilobytes, so a megabyte is far more than any honest message and far less than
    /// enough to hurt.
    /// </remarks>
    public const int MaxMessageBytes = 1024 * 1024;

    /// <summary>How many clients may be connected at once.</summary>
    /// <remarks>
    /// A bar per monitor, a CLI call or two, and a tail. Anything past that is a
    /// runaway rather than a workflow, and each connection costs a lock taken on the
    /// daemon thread for every published event.
    /// </remarks>
    public const int MaxClients = 32;

    /// <summary>How many distinct topics one client may subscribe to.</summary>
    public const int MaxSubscriptionsPerClient = 64;
}
