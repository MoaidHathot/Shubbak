using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Shubbak.Config;
using Shubbak.Core.Animation;
using Shubbak.Core.Diagnostics;
using Shubbak.Core.Geometry;
using Shubbak.Core.Commands;
using Shubbak.Core.Layouts;
using Shubbak.Core.Rendering;
using Shubbak.Core.Tree;
using Shubbak.Core.Wm;
using Shubbak.Ipc;
using Shubbak.Native;

namespace Shubbak.Wm;

/// <summary>
/// The Shubbak daemon: wires the platform layer to the state machine.
/// </summary>
/// <remarks>
/// <para>
/// This is the only class that talks to both sides, and it is deliberately thin.
/// Everything it does is translate: a WinEvent becomes a
/// <see cref="WindowManager"/> call, a keystroke becomes a
/// <see cref="WmCommand"/>, and the resulting placements become a
/// <c>SetWindowPos</c> posted to each window.
/// </para>
/// <para>
/// All of it runs on a single thread with a message pump. Both hook kinds require
/// one, and single-threading removes the need for locks around the tree - which
/// matters, because a tree mutated concurrently with an arrange pass would produce
/// corrupt geometry that is essentially impossible to reproduce.
/// </para>
/// </remarks>
public sealed class WmDaemon : IDisposable
{
    private readonly WindowManager _wm;
    private readonly CommandExecutor _executor;
    private readonly BindingTable _bindings = new();
    private readonly RuleEngine _rules = new();
    private readonly WindowCommitter _committer = new();
    private readonly MessageLoop _loop = new();
    private readonly AnimationEngine _animation = new();
    private readonly UserActivityProbe _activityProbe = new();

    /// <summary>
    /// Which windows Shubbak manages, and which it has decided not to.
    /// </summary>
    /// <remarks>
    /// Sets that have to agree with one another, kept together with the
    /// operations that move a window between them. Nearly every window-lifecycle bug
    /// this program has had lived in their interplay rather than in any one of them.
    /// </remarks>
    private readonly WindowRegistry _windows = new();
    private readonly WindowManagementController _management;

    /// <summary>
    /// Which contexts hold, and why.
    /// </summary>
    /// <remarks>
    /// Fed from three places and read from one. Window events and the monitor sync feed
    /// it facts; the state machine's events mark it dirty; commands pin it. The tick
    /// evaluates it, and a change re-applies the effective configuration - the file's
    /// settings with the active contexts layered on. See <c>ideas/contexts.md</c>.
    /// </remarks>
    private readonly ContextEngine _contexts = new();

    /// <summary>
    /// The configuration as the file has it, before any context is layered on.
    /// </summary>
    /// <remarks>
    /// <c>_config</c> is what is in force, which with no active context is this same
    /// object. Kept apart so a context can be taken off again: the effective config is
    /// always recomputed from here rather than undone.
    /// </remarks>
    private ShubbakConfig _baseConfig = ShubbakConfig.Default;

    /// <summary>Who sent the command being run, when it came over the pipe.</summary>
    /// <remarks>
    /// Ambient rather than threaded through every command path, because exactly one
    /// command reads it and the message loop runs one command at a time. Null for a
    /// command from a keybinding, a rule, or a context's on-enter.
    /// </remarks>
    private CommandOrigin? _commandOrigin;

    /// <summary>How long each tick took, and how far apart they landed.</summary>
    /// <remarks>
    /// The interval is the one that answers whether the loop runs at the rate it asks
    /// for. It asks for 8 ms and sleeps for it, and a plain sleep is rounded up to the
    /// system timer resolution - so the honest answer has to be measured rather than
    /// assumed from the number in the call.
    /// </remarks>
    private readonly LatencyStats _tickDuration = new(4096, "tick duration");

    private readonly LatencyStats _tickInterval = new(4096, "tick interval");

    /// <summary>
    /// How far apart ticks landed, counted only while something was moving.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separate from <see cref="_tickInterval"/> because that one is bimodal and
    /// therefore unreadable. The loop waits 250 ms when idle and 7 ms while
    /// animating, so a percentile over both is a statement about the ratio between
    /// them rather than about either - on a desktop nobody is touching it reads about
    /// 4 Hz and means nothing.
    /// </para>
    /// <para>
    /// A percentile over this one is a frame rate, which is the number the animation
    /// work has to be judged by and the number nothing has ever reported.
    /// </para>
    /// </remarks>
    private readonly LatencyStats _frameInterval = new(4096, "frame interval");

    /// <summary>How long committing one frame of motion took.</summary>
    /// <remarks>
    /// Timed on its own rather than as part of the tick, because ADR 0001 measured
    /// 94.6% of frame time inside this call at twenty windows - 93% to 97% across the
    /// configurations it tried - and nothing has checked that since the spike. Paired
    /// with <see cref="_frameBatchSize"/>, without which the duration means nothing.
    /// </remarks>
    private readonly LatencyStats _commitFrameDuration = new(4096, "commit frame");

    /// <summary>How long placing the windows of one layout pass took.</summary>
    /// <remarks>
    /// <para>
    /// The frame commit above was timed from the first measurement onwards and the
    /// layout commit never was, which is how the layout commit got to be the slowest
    /// thing the tick did without anyone seeing it. It placed windows synchronously,
    /// and a window that has just appeared is busy building itself: a File Explorer
    /// window held this call for 98 ms on the tick that saw it shown, and six of the
    /// fourteen animation frames due to its neighbours in that time were never
    /// emitted. The report showed the frames missing and nothing about why.
    /// </para>
    /// <para>
    /// Placements are posted now and this should read in microseconds. It is kept so
    /// that if it ever does not, the report says so.
    /// </para>
    /// </remarks>
    private readonly LatencyStats _commitDuration = new(1024, "commit layout");

    /// <summary>How long a whole layout pass took: arrange, schedule, commit, focus, border.</summary>
    /// <remarks>
    /// The pass is what stands between a keystroke and the first frame of the motion
    /// it asks for, so this is the latency figure for the keyboard. The commit and
    /// the focus hand-off below are its two calls into other processes, timed apart;
    /// the rest is the layout engine and the tree.
    /// </remarks>
    private readonly LatencyStats _layoutDuration = new(1024, "layout pass");

    /// <summary>How long handing the foreground to the focused window took.</summary>
    /// <remarks>
    /// The other synchronous call a layout pass made, and the one that blocked for
    /// longest: <c>BringWindowToTop</c> sends the activation to the window being raised
    /// and the deactivation to the one losing out, and waits on both - 363 ms measured
    /// against a thread pausing between pumps. Timed separately from the commit so
    /// that a slow pass can be attributed to one or the other from the report alone.
    /// </remarks>
    private readonly LatencyStats _focusDuration = new(1024, "focus hand-off");

    /// <summary>How many windows moved in each frame.</summary>
    /// <remarks>
    /// A frame of two windows and a frame of twenty are not the same measurement, and
    /// a duration without this beside it cannot be compared against anything.
    /// </remarks>
    private readonly LatencyStats _frameBatchSize = new(4096, "frame batch");

    /// <summary>Bytes allocated by each tick, on this thread.</summary>
    /// <remarks>
    /// The line ADR 0001 constraint 2 draws, which has never been measured in the
    /// shipping binary. Allocation here means a collection here, and a collection
    /// suspends every thread in the process - including the one holding a keystroke
    /// the user is waiting on.
    /// </remarks>
    private readonly LatencyStats _tickAllocation = new(4096, "tick allocation");

    /// <summary>
    /// Bytes allocated by each part of the tick, so the total can be attributed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The whole-tick figure said p50 0 B and p99 about 49 KB, which established
    /// that the tick allocates in bursts and nothing else. Three candidates fit that
    /// shape equally well - the layout pass, which builds arrays per container; the
    /// event drain, which serialises a JSON payload per published event; and the log
    /// calls, which build a string per keystroke because the ring's threshold sits a
    /// level below the sink's and quietly makes <c>IsEnabled(Debug)</c> true.
    /// </para>
    /// <para>
    /// Splitting the measurement is cheaper than arguing about it. Each of these is
    /// two thread-local reads, and knowing which one it is decides whether the
    /// logging threshold is worth changing at all.
    /// </para>
    /// </remarks>
    private readonly LatencyStats _drainAllocation = new(4096, "drain allocation");

    private readonly LatencyStats _layoutAllocation = new(4096, "layout allocation");

    private readonly LatencyStats _frameAllocation = new(4096, "frame allocation");

    /// <summary>
    /// Bytes allocated publishing state to IPC subscribers.
    /// </summary>
    /// <remarks>
    /// Counted apart from the drain it happens inside, because the drain has three
    /// suspects and they want different fixes. This one is
    /// <c>StateProjection.Payload</c>, a full JSON serialisation per event, evaluated
    /// as an argument and so built whether or not anyone is subscribed to the topic.
    /// What is left of the drain once this is subtracted is the log strings and the
    /// event handling itself.
    /// </remarks>
    private readonly LatencyStats _publishAllocation = new(4096, "publish allocation");

    /// <summary>Wall-clock milliseconds spent with something in motion.</summary>
    private double _animatingMs;

    /// <summary>Frames actually committed, against what the interval asked for.</summary>
    private long _framesDelivered;

    /// <summary>Motions started, so the report can say how many animations that was.</summary>
    private long _animationsStarted;

    private readonly long _startedTicks = Stopwatch.GetTimestamp();

    /// <summary>Window geometry captured when a mouse drag started.</summary>
    private readonly Dictionary<nint, Rect> _dragOrigin = [];

    /// <summary>The window currently wearing the focused border.</summary>
    private WindowNode? _borderedWindow;
    private long _lastBorderRefreshTicks;

    private WinEventSource? _winEvents;
    private KeyboardSource? _keyboard;

    /// <summary>
    /// The chord the system watches for while suspended, so suspending is undoable.
    /// </summary>
    private readonly ResumeHotKey _resumeHotKey = new();

    /// <summary>
    /// The icon beside the clock.
    /// </summary>
    /// <remarks>
    /// The one place Shubbak can be reached without the keyboard, which matters most
    /// in exactly the state where the keyboard has been given away. Suspending is
    /// undoable from here even if the resume chord is taken by something else.
    /// </remarks>
    private readonly TrayIcon _tray = new();

    /// <summary>
    /// The window that holds the keyboard while an empty workspace is displayed.
    /// </summary>
    /// <remarks>
    /// Constructed here and created on first use, so a configuration that says
    /// <c>empty-workspace-focus "desktop"</c> never owns the window at all. See
    /// <see cref="ReleaseStaleForeground"/> for why it exists.
    /// </remarks>
    private readonly FocusSink _sink = new();

    /// <summary>
    /// Whether the config was written just now, on the user's behalf, because there
    /// was none.
    /// </summary>
    /// <remarks>
    /// Set by the entry point, which is where the writing happens, and read once the
    /// tray icon is up: that is the earliest moment there is anywhere to say so that
    /// somebody who started the window manager from the Start Menu will see. The
    /// notification names the file and the one key that leads to everything else.
    /// </remarks>
    public bool FirstRun { get; init; }

    /// <summary>
    /// Whether the hooks have been let go of.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="WindowManager.IsPaused"/>, and the difference is the
    /// reason both exist. Pausing stops Shubbak rearranging the desktop and keeps the
    /// keyboard hook, so bindings still work and the command that resumes is one of
    /// them. Suspending gives the keyboard back, which is what a game needs and what
    /// pausing cannot do.
    /// </remarks>
    private bool _suspended;

    /// <summary>Whether the hooks have been let go of.</summary>
    internal bool IsSuspended => _suspended;

    /// <summary>
    /// Whether the exit under way is <c>exit-all</c>: the bar, the palette and the
    /// watcher are to leave with the window manager rather than wait for it.
    /// </summary>
    /// <remarks>
    /// Set by the command and read by <see cref="LeaveCleanly"/>, which is the one
    /// place the shutdown notice is written, so that every way out - the loop ending,
    /// the session ending - says the same thing. Never cleared: an exit does not come
    /// back from.
    /// </remarks>
    private bool _exitingEverything;

    private ShubbakConfig _config = ShubbakConfig.Default;
    private string? _configPath;

    private bool _layoutDirty;

    /// <summary>How the next layout pass should animate whatever it moves.</summary>
    /// <remarks>
    /// Carried from the events that made the layout dirty, because the reason for a
    /// pass is known when it is requested and gone by the time it runs. Without it the
    /// layout-change and workspace-switch profiles were unreachable: both were parsed,
    /// documented and tunable, and nothing ever constructed either.
    /// </remarks>
    private AnimationKind _pendingLayoutKind = AnimationKind.WindowMove;

    private bool _disposed;

    private Session? _session;
    private readonly HashSet<int> _claimedSessionEntries = [];
    private bool _restoring;
    private int _revived;
    private int _revivalBudget;

    private long _lastSessionSaveTicks;
    private long _lastMonitorSyncTicks;

    /// <summary>
    /// Arrivals and newly shrunken tiles still being watched, and how many times
    /// each has been checked. See <see cref="WatchForDrift"/>.
    /// </summary>
    /// <remarks>
    /// Small and short-lived: an entry exists only for the second or so after a window
    /// is placed, and every entry is removed after a fixed number of checks whatever
    /// the outcome. It cannot grow with the number of windows on the desktop.
    /// </remarks>
    private readonly Dictionary<nint, (long Placed, int Attempt)> _settling = [];

    /// <summary>
    /// Reused by the settle pass, so that a dictionary can be modified while the
    /// windows due a check are being walked.
    /// </summary>
    private readonly List<nint> _settleScratch = [];

    /// <summary>
    /// Whether the log level came from the command line, and so must not be
    /// overridden by config.
    /// </summary>
    private readonly bool _logLevelFromCommandLine =
        Environment.GetCommandLineArgs().Contains("--log-level", StringComparer.Ordinal);

    private long _lastTickTicks;

    private readonly WinEventNotification[] _eventScratch = new WinEventNotification[256];
    private readonly KeyEvent[] _keyScratch = new KeyEvent[64];
    private readonly long[] _editGestures = new long[256];
    private long _nextEditGesture;

    /// <summary>
    /// Per-frame animation output. Pre-allocated because the tick path must not
    /// allocate (docs/adr/0001-language-choice.md, constraint 2).
    /// </summary>
    private AnimationFrame[] _frameScratch = new AnimationFrame[128];

    /// <summary>Reused across frames so committing never allocates either.</summary>
    private readonly List<Placement> _commitScratch = [];

    /// <summary>
    /// Placements held back until the motion covering them lands.
    /// </summary>
    /// <remarks>
    /// The whole placement, not just the handle, because a window leaving the screen
    /// is both hidden and positioned and the rectangle has to survive the wait.
    /// Re-checked against the registry when it runs, so a window released mid-flight
    /// is simply not found and left alone rather than cloaked after Shubbak has
    /// stopped managing it.
    /// </remarks>
    private readonly List<Placement> _deferredConceal = [];

    private IpcServer? _ipc;

    /// <summary>
    /// Work handed in by IPC threads, to be run on the daemon thread.
    /// </summary>
    /// <remarks>
    /// The tree must never be touched from a pipe thread: an arrange pass running
    /// concurrently with a mutation would observe a half-changed tree and produce
    /// geometry that is essentially impossible to reproduce or debug.
    /// </remarks>
    private readonly WorkInbox _inbox = new();

    /// <summary>Where the session is stored; null uses the default location.</summary>
    private readonly string? _sessionPath;

    /// <summary>
    /// The recorded arrangements, read once at start and rewritten on every save or
    /// delete. Kept beside the session file.
    /// </summary>
    private readonly ArrangementStore _arrangements;

    public WmDaemon(string? sessionPath = null)
    {
        _sessionPath = sessionPath;
        _arrangements = new ArrangementStore(sessionPath is null
            ? null
            : Path.Combine(Path.GetDirectoryName(sessionPath) ?? string.Empty, "arrangements.json"));
        _arrangements.Load();
        _wm = new WindowManager();
        _executor = new CommandExecutor(_wm);
        _management = new WindowManagementController(_windows, Win32Window.Exists,
            handle => TryManage(handle, forced: true), handle => TryUnmanage(handle), RestoreDefaultManagement);

        // The one thing the sink cannot work out for itself: which window had the
        // foreground before it. The hook records every change the system reports,
        // except to Shubbak's own windows, which is exactly the right answer. Read
        // through the field rather than captured, so the source made on resume is the
        // one consulted; null while suspended, when the sink is retired anyway.
        _sink.PreviousForeground = () => _winEvents?.LastForeground ?? 0;
    }

    public WindowManager Manager => _wm;

    /// <summary>
    /// Which windows the daemon has taken on, for queries that describe the desktop
    /// rather than the tree.
    /// </summary>
    /// <remarks>
    /// Read only from the message loop. The registry is not synchronised, and the
    /// enumeration half of <c>query all-windows</c> deliberately does not touch it -
    /// that is why the join is marshalled here rather than done on the pipe thread.
    /// </remarks>
    internal WindowRegistry Windows => _windows;
    internal WindowIconCache Icons { get; } = new();

    /// <summary>Starts the daemon and pumps messages until <see cref="Stop"/>.</summary>
    public void Run(string? configPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Startup is eight distinct pieces of work and used to report none of them.
        // When it took eleven seconds, the log said only that adoption had finished
        // and, much later, that the work area had settled - with no way to tell which
        // of the six things between them was responsible.
        long phase = Stopwatch.GetTimestamp();

        // Before any window or monitor is touched: without it Windows reports
        // virtualised coordinates on scaled displays and every computed rectangle
        // lands in the wrong place.
        MonitorSource.EnableDpiAwareness();
        phase = ReportPhase("dpi awareness", phase);

        _configPath = configPath;
        _ = LoadConfig(configPath, initial: true);
        phase = ReportPhase("config", phase);

        SyncMonitors();
        phase = ReportPhase("monitors", phase);

        // Subscribe before taking either desktop snapshot. A window appearing
        // between enumeration and hook installation was in neither and could stay
        // unmanaged indefinitely. Queued notifications reconcile the snapshots once
        // the pump starts, as they already do on resume.
        _winEvents = new WinEventSource { WorkQueued = _loop.Wake };
        _winEvents.Start();
        phase = ReportPhase("window event hooks", phase);

        AdoptExistingWindows();
        phase = ReportPhase("adopting windows", phase);
        SeedContextFacts();

        _keyboard = new KeyboardSource { WorkQueued = _loop.Wake };
        _keyboard.Start(_bindings.Capture);
        phase = ReportPhase("keyboard hook", phase);

        // The one question the monitor poll asks of the shell, moved off this thread:
        // the shell answers it in its own time, which during a File Explorer close was
        // measured at a third of a second. See UserActivityProbe.
        _activityProbe.Start();

        _ipc = new IpcServer
        {
            Warn = message => Log.Warn(LogCategory.Ipc, message),
            HandlerFaulted = (method, ex) => Log.Error(LogCategory.Ipc, $"the '{method}' handler failed; the request was answered with the failure", ex),
        };

        // A leased pin dies with the connection that made it. The notice arrives on a
        // pipe thread; the pins belong to the loop.
        _ipc.ClientDisconnected = id => _ = InvokeAsync(() => ReleaseLeases(id));

        _ipc.Start(new WmDaemonIpc(this).HandleAsync);
        phase = ReportPhase("ipc server", phase);

        StartTray();
        phase = ReportPhase("tray icon", phase);

        RunStartupCommands();
        phase = ReportPhase("startup commands", phase);

        // After the companions are launched, so that by the time the toast is read the
        // bar it mentions is on screen and the palette it mentions is listening.
        if (FirstRun) AnnounceFirstRun();

        SettleWorkArea();
        _ = ReportPhase("settling the work area", phase);

        _layoutDirty = true;
        _loop.Tick += OnTick;
        _loop.NextTimeout = NextTimeout;
        _loop.MessageReceived = OnLoopMessage;

        Log.Info(LogCategory.Wm, $"started in {Since(_startedTicks):F0} ms: " +
            $"{_windows.ManagedCount} windows adopted, " +
            $"{_wm.Root.Monitors.Count} monitors, {_config.Keybindings.Count} keybindings, " +
            $"{_config.Rules.Count} rules" +
            $"{(_contexts.Count > 0 ? $", {_contexts.Count} contexts" : "")}");

        _loop.Run(TimeSpan.FromMilliseconds(8));

        LeaveCleanly();
    }

    /// <summary>
    /// The work that must happen between the loop ending and the process ending.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Announced first, before the work below, and deliberately so. Publishing only
    /// queues the message onto each client's outbox for its writer task to send, and
    /// the server gives those writers a bounded moment on the way out rather than
    /// waiting on them - so the more real work that happens between saying this and
    /// tearing the pipe down, the likelier it is to arrive. Saving the session and
    /// un-concealing take tens of milliseconds, which is the margin.
    /// </para>
    /// <para>
    /// The notice says whether the rest of Shubbak is to leave too. After
    /// <c>wm-exit</c> the palette and the watcher stay for the window manager's
    /// return; after <c>exit-all</c> they go, and so does the bar - which goes either
    /// way, being the one launched-by and gone-with program of the three.
    /// </para>
    /// <para>
    /// Still best-effort. A bar has to cope with the pipe simply going away too,
    /// because a kill gives no warning at all; this makes the ordinary case prompt
    /// rather than making it certain.
    /// </para>
    /// <para>
    /// Safe to run twice. It is, when the session ends: once from inside the message
    /// that says so, because the process may not outlive that message, and once more
    /// from <see cref="Run"/> when it does.
    /// </para>
    /// </remarks>
    private void LeaveCleanly()
    {
        _ipc?.Publish(IpcProtocol.ShutdownTopic, ShutdownNotice.Payload(_exitingEverything));

        // A clean shutdown is the one chance to record the arrangement exactly as
        // the user left it, rather than as it was up to thirty seconds earlier.
        // Hooks were off during suspension: a tray window dismissed then must not
        // be saved as ours and resurrected by the next start.
        if (_suspended) ReleaseDepartedWindows();
        SessionStore.Save(_wm.Root, _sessionPath, focusedMonitor: _wm.FocusedMonitor);

        RestoreConcealedWindows();

        // Log writing is buffered onto its own thread, so the last lines - the ones
        // that say why we are stopping - are still in the queue at this point.
        Log.Flush();
    }

    /// <summary>
    /// Windows, or an installer, is closing this process.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called from the tray window's <c>WM_ENDSESSION</c>, on this thread, while the
    /// loop is inside <c>DispatchMessage</c>. Everything is done here and now rather
    /// than by stopping the loop and letting <see cref="Run"/> finish, because the
    /// system is allowed to end the process the moment the message returns - and at
    /// logoff it does, which is how thirty seconds of layout were lost and every
    /// concealed window stayed concealed until the next run adopted it.
    /// </para>
    /// <para>
    /// The loop is stopped as well, for the case where there is time: an installer
    /// waits for the process to exit on its own before it forces anything, and a
    /// process that exits promptly is one the installer does not have to kill.
    /// </para>
    /// </remarks>
    private void OnSessionEnding(bool byInstaller)
    {
        Log.Info(LogCategory.Wm, byInstaller
            ? "an installer is replacing the files; leaving cleanly and registered to come back"
            : "the session is ending; leaving cleanly");

        LeaveCleanly();
        Stop();
    }

    /// <summary>
    /// Brings every concealed window back before exiting.
    /// </summary>
    /// <remarks>
    /// Without this, every window on an inactive workspace is left off screen when
    /// Shubbak stops - process still running, nothing in Alt+Tab or the taskbar, and
    /// no way for the user to reach it. Cloaking makes that recoverable on the next
    /// run, but leaving the desktop as it was found is the correct behaviour.
    /// </remarks>
    private void RestoreConcealedWindows()
    {
        int restored = _committer.RestoreAll();

        if (restored > 0)
            Log.Info(LogCategory.Window, $"restored {restored} concealed window(s) on shutdown");
    }

    /// <summary>
    /// Takes Shubbak's border off every window on the way out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The border is drawn by the compositor on the window's own frame, so it outlives
    /// the process that asked for it. Releasing a single window has always cleared it,
    /// for a reason written down there: leaving it lit marks something Shubbak no
    /// longer controls, which is the opposite of the signal it exists to give. Exiting
    /// releases every window at once and did not clear any of them.
    /// </para>
    /// <para>
    /// The mark therefore survived a restart, and on anything whose frame outlives the
    /// application - a UWP window, whose frame belongs to ApplicationFrameHost - it
    /// survived the app being closed and reopened too. Somebody who stopped Shubbak was
    /// left with a desktop of windows still wearing its colours and nothing running
    /// that would ever take them off.
    /// </para>
    /// <para>
    /// Every failure is swallowed. This runs while shutting down, often after something
    /// has already gone wrong, and a window that has just closed underneath the
    /// enumeration must not be the reason the rest keep their borders.
    /// </para>
    /// </remarks>
    private void ClearBordersOnShutdown()
    {
        if (!_config.Effects.Enabled) return;

        int cleared = 0;

        foreach (WindowNode window in _wm.Root.DescendantWindows())
        {
            nint handle = (nint)window.Handle;

            try
            {
                if (!Win32Window.Exists(handle)) continue;

                WindowActions.ClearBorderColour(handle);
                cleared++;
            }
            catch (Exception ex)
            {
                Log.Warn(LogCategory.Window, $"could not clear the border on 0x{handle:X}: {ex.Message}");
            }
        }

        if (cleared > 0)
            Log.Info(LogCategory.Window, $"cleared the border on {cleared} window(s) on shutdown");
    }

    public void Stop() => _loop.Stop();

    /// <summary>Milliseconds since a <see cref="Stopwatch"/> timestamp.</summary>
    private static double Since(long ticks) =>
        (Stopwatch.GetTimestamp() - ticks) * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// Logs how long one startup phase took, and returns the timestamp for the next.
    /// </summary>
    /// <remarks>
    /// At debug rather than trace: this is the first thing to look at when someone
    /// says starting up is slow, and asking them to reproduce at trace level - which
    /// also logs every window it considers - is asking them to find one number in
    /// several hundred lines.
    /// </remarks>
    private static long ReportPhase(string name, long since)
    {
        double elapsed = Since(since);

        // Only the slow ones. Six lines saying "0 ms" on every start would bury the
        // one line that matters on the start where something goes wrong.
        if (elapsed >= 50) Log.Debug(LogCategory.Wm, $"startup: {name} took {elapsed:F0} ms");

        return Stopwatch.GetTimestamp();
    }

    // ---- the tick ----------------------------------------------------------

    /// <summary>
    /// How long the pump may wait before the next pass.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While something is moving, a frame interval - and the finer system timer, which
    /// is what makes a frame interval mean anything. Every wait with a timeout is
    /// quantised by that timer, so without raising it a request to wake in seven
    /// milliseconds returns in fifteen exactly as a sleep did, and the animation runs
    /// at half the rate it was designed for however the waiting is done.
    /// </para>
    /// <para>
    /// Otherwise a long wait, released the moment anything queues work. Periodic
    /// housekeeping - monitors, the focus border, the session - is on the order of
    /// seconds, so waking eight times a second to find nothing to do was the loop's
    /// own invention rather than anything the work required.
    /// </para>
    /// </remarks>
    private TimeSpan NextTimeout()
    {
        // The timer follows motion, and nothing else. It is a process-wide setting
        // that defeats timer coalescing and the deeper idle states, so it is held for
        // the thing it was raised for - animation frames landing when they are due -
        // and not for a pending layout pass, which is one pass rather than a sequence
        // of them and does not care whether it starts seven or fifteen milliseconds
        // from now.
        //
        // _layoutDirty is set by almost everything, so the timer was in practice raised
        // whenever anything happened at all. With `animation { enabled #false }` in the
        // config it was still raised on every dirty tick - for a feature the user had
        // switched off. It is now never raised in that case, which is what the comment
        // on TimerResolution has always claimed.
        if (_animation.IsAnimating)
        {
            _timerResolution.Acquire();

            // Sampled here rather than read when a report is asked for. The timer is
            // held only while something is moving, so by the time anyone runs
            // `diagnose` it has correctly been released - and reporting that instant
            // said "fine timer held: False", which reads as a fault and is in fact the
            // release working as intended. What is worth knowing is whether it was
            // held while it mattered.
            _fineTimerHeldWhileAnimating = _timerResolution.IsHeld;

            // Tells the pump which bucket this wait belongs in. A frame interval and a
            // quarter-second idle wait differ by an order of magnitude in both what is
            // asked for and what resolution is available, so measured together they
            // describe neither.
            _loop.IsPacingFrames = true;

            if (_loop.HasHighResolutionFrameTimer)
            {
                double remaining = _framePacer.Remaining(ClockMilliseconds(Stopwatch.GetTimestamp()), FrameInterval.TotalMilliseconds);
                // Preserve a positive sub-tick remainder rather than turn it into a
                // zero wait while the due check still says to wait.
                return remaining <= 0 ? TimeSpan.Zero
                    : TimeSpan.FromTicks(Math.Max(1L, (long)Math.Ceiling(remaining * TimeSpan.TicksPerMillisecond)));
            }

            // Only what is left of the current frame, not a fresh one. The pump is
            // woken by keyboard and window events as well as by its own timeout - and
            // during a workspace switch, by a storm of cloak and uncloak events - so
            // asking for a full interval after each of those pushed the frame out by
            // up to a whole interval every time one arrived. Measured: 14.49 ms
            // between frames against the 11.11 asked for, with 30-40% of each motion's
            // frames never delivered.
            double sinceFrameMs = _lastFrameTicks == 0
                ? 0
                : (Stopwatch.GetTimestamp() - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;

            return RemainingUntilFrame(sinceFrameMs, FrameInterval.TotalMilliseconds);
        }

        _timerResolution.Release();
        _loop.IsPacingFrames = false;

        return IdleWait(
            _suspended,
            _layoutDirty || _committer.VeiledCount > 0,
            _settling.Count > 0,
            FrameInterval,
            SettleInterval,
            IdleInterval);
    }

    /// <summary>
    /// How long to wait when nothing is moving.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separated from <see cref="NextTimeout"/> and made pure so the decision can be
    /// stated in a test rather than inferred from a running daemon. Everything the
    /// animation branch needs - the fine timer, the frame clock, the pacing flag - is
    /// stateful and stays there; this half is arithmetic.
    /// </para>
    /// <para>
    /// <b>Suspended waits forever</b>, and that is a deliberate change from the second
    /// it used to wait. The old reasoning was that a wait has to end eventually and
    /// that once a second is free. The first half is not true here and the second was
    /// never the point: every path that can end a suspension signals the pump.
    /// <c>InvokeAsync</c> wakes it for anything arriving over the pipe, and
    /// <c>MessageLoop</c>'s wake handle is an <c>AutoResetEvent</c>, so a signal
    /// raised while a pass is already running is remembered rather than lost. The
    /// resume hotkey does not even need that: <c>RegisterHotKey</c> posts to the
    /// thread's queue, which the wait watches through <c>QS_ALLINPUT</c>, and it is
    /// the key the user will actually press - so the one recovery that has to work
    /// cannot be missed.
    /// </para>
    /// <para>
    /// Measured before changing it: a suspended daemon ticked at 1.07 Hz with a median
    /// tick under five microseconds, so this saves a few microseconds a second and
    /// nothing else. It is here because "suspended" ought to mean no wake-ups at all
    /// rather than nearly none, not because the wake-ups cost anything. What is
    /// genuinely worth knowing is that the bar beside it was spinning at 62.5 Hz for
    /// the same desktop, which is where the actual saving was.
    /// </para>
    /// <para>
    /// The one thing this gives up: <c>Ticks</c> and the tick-interval histogram stop
    /// accumulating while suspended, so <c>diagnose</c> reports the loop as it was
    /// when the suspension began. That is arguably what an idle loop should report,
    /// but it is a change in what the number means.
    /// </para>
    /// </remarks>
    /// <param name="suspended">Whether the hooks have been released.</param>
    /// <param name="layoutDirty">
    /// Whether a pass is owed. Checked <i>before</i> the suspension, because a
    /// suspended daemon still lays out when a command tells it to, and a wait with no
    /// end would otherwise leave that pass sitting until something else happened to
    /// wake the loop. It cannot arise in practice - whatever set the flag woke the
    /// pump on its way past - but an infinite wait is the wrong place to be relying on
    /// that. Also true while a window is veiled on arrival, which wants the same
    /// cadence: the veil comes off on the tick that sees the placement land, and a
    /// tick that waits a quarter of a second to look keeps the window invisible for
    /// that long after it was ready.
    /// </param>
    /// <param name="settling">Whether a placement is due another look.</param>
    /// <param name="frame">One animation frame, for a pass that wants to run now.</param>
    /// <param name="settle">The gap between looks at a settling window.</param>
    /// <param name="idle">The ceiling: how stale the world may get on a still desktop.</param>
    internal static TimeSpan IdleWait(
        bool suspended,
        bool layoutDirty,
        bool settling,
        TimeSpan frame,
        TimeSpan settle,
        TimeSpan idle)
    {
        // A pending pass wants to run promptly whatever else is true.
        if (layoutDirty) return frame;

        // Nothing is watching the desktop and nothing is pending, so there is nothing
        // for a timeout to discover. Only a message or a signal can matter now, and
        // both interrupt the wait.
        if (suspended) return Timeout.InfiniteTimeSpan;

        // A window placed moments ago is due another look. Without this the pump
        // would sleep for the idle interval and the check would happen whenever
        // something else next woke it - which on a still desktop is a long time, and
        // is exactly the situation the check exists for.
        //
        // The idle interval is still the ceiling: this only ever shortens the wait.
        return settling ? settle : idle;
    }

    /// <summary>
    /// How long to wait when the only thing pending is a look at a settling window.
    /// </summary>
    /// <remarks>
    /// Coarse on purpose. The settle checks are hundreds of milliseconds apart, so
    /// waking more often than this would buy nothing but wake-ups, and this path is
    /// reached only while a window is settling.
    /// </remarks>
    private static readonly TimeSpan SettleInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Whether the fine timer was held the last time a frame was being paced.
    /// </summary>
    /// <remarks>
    /// False until something has animated. See the sampling site for why this is not
    /// simply <c>_timerResolution.IsHeld</c> read at report time.
    /// </remarks>
    private bool _fineTimerHeldWhileAnimating;

    /// <summary>
    /// How long to wait before the next animation frame is due.
    /// </summary>
    /// <param name="sinceLastFrameMs">Time since the last committed frame.</param>
    /// <param name="frameMs">One frame, in milliseconds.</param>
    /// <remarks>
    /// <para>
    /// Never negative. A frame already overdue asks for no wait at all, which the pump
    /// treats as "do not wait" - the tick that follows finds the frame due, commits it
    /// and restarts the clock, so this can return zero at most once per frame rather
    /// than spinning.
    /// </para>
    /// <para>
    /// That safety depends on agreeing with <see cref="IsFrameDue"/>: if this returned
    /// zero while that still refused the frame, the loop would zero-wait in a circle
    /// and burn a core. They are held together by a test rather than by hoping.
    /// </para>
    /// </remarks>
    internal static TimeSpan RemainingUntilFrame(double sinceLastFrameMs, double frameMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, frameMs - sinceLastFrameMs));

    /// <summary>
    /// How long one animation frame lasts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The display's refresh rate unless the configuration names a number. Was a fixed
    /// 7 ms - "roughly 144 Hz, the rate ADR 0001 gates the animation path on" - which
    /// conflated the rate the design was <i>proved sound at</i> with the rate it should
    /// <i>ask for</i>, and then a configured constant, which moved the guess from the
    /// program to the user without making it any better informed.
    /// </para>
    /// <para>
    /// Neither could know what the panel does. Asking is one call, and the answer
    /// changes when a monitor is plugged in or a refresh rate switched, which is why it
    /// is re-read by the monitor sync rather than once at startup.
    /// </para>
    /// </remarks>
    private TimeSpan FrameInterval =>
        AnimationOptions.PeriodFor(_config.Animation.FramesPerSecond ?? _displayHz);

    /// <summary>
    /// The refresh rate frames are paced to when the configuration does not say.
    /// </summary>
    /// <remarks>
    /// The fastest display attached, not the slowest and not the focused one. One
    /// clock has to serve every monitor, and pacing to the slowest starves the fastest
    /// of frames it could have shown, whereas pacing to the fastest only ever offers
    /// the slower panel frames its compositor discards. Overshooting wastes work;
    /// undershooting loses motion that cannot be recovered.
    /// </remarks>
    private int _displayHz = AnimationOptions.FallbackFps;

    /// <summary>
    /// The longest the loop sits idle before looking around on its own.
    /// </summary>
    /// <remarks>
    /// Not infinite. Everything that changes the tree signals the pump, but a monitor
    /// being unplugged does not, and neither does a window that resized itself - so
    /// there has to be a floor under how stale the world can get.
    /// </remarks>
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(250);

    private readonly TimerResolution _timerResolution = new(1);

    private void OnTick()
    {
        // A thread-local read, not a collection or a walk. Taken here and again in
        // the finally so the figure covers the whole tick.
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        bool reported = false;

        // Phase boundaries, for the slow-tick report. Plain timestamps in locals: the
        // tick may not allocate, and a tick that is not slow pays eleven reads of the
        // performance counter and nothing else.
        long now = Stopwatch.GetTimestamp();
        long afterKeys = now, afterEvents = now, afterInbox = now, afterContexts = now, afterLayout = now;
        long afterFrame = now, afterFlush = now, afterSettle = now, afterFullscreen = now, afterMonitors = now, afterBorder = now;
        int keys = 0, events = 0, inbox = 0;

        try
        {
            double deltaMs = _lastTickTicks == 0
                ? 0
                : (now - _lastTickTicks) * 1000.0 / Stopwatch.Frequency;
            _lastTickTicks = now;

            if (deltaMs > 0) _tickInterval.Record(deltaMs);

            // Read before anything can start or finish a motion, so a motion that both
            // begins and ends inside this tick is still recognised as one.
            bool wasAnimating = _animation.IsAnimating;

            long beforeDrain = GC.GetAllocatedBytesForCurrentThread();

            keys = DrainKeyboard();
            afterKeys = Stopwatch.GetTimestamp();
            events = DrainWindowEvents();
            afterEvents = Stopwatch.GetTimestamp();
            inbox = DrainInbox();
            afterInbox = Stopwatch.GetTimestamp();

            _drainAllocation.Record(GC.GetAllocatedBytesForCurrentThread() - beforeDrain);

            // After the drains, so a tick sees the whole of what arrived, and before the
            // layout pass, so a context that changes the gaps is laid out in the same
            // pass. Two comparisons when nothing is dirty and nothing is due; not while
            // suspended, when nothing is watching the desktop the contexts describe.
            if (!_suspended) EvaluateContexts(now);
            afterContexts = Stopwatch.GetTimestamp();

            // Paused means the daemon keeps its hands off the desktop. The flag is left
            // set, so everything that accumulated while paused is applied in a single
            // pass on resuming rather than being lost.
            if (_layoutDirty && !_wm.IsPaused)
            {
                long beforeLayout = GC.GetAllocatedBytesForCurrentThread();

                // Cleared only once the pass has finished. Clearing first meant a
                // throw left the desktop in whatever half-applied state the exception
                // produced, with nothing to retry it until some unrelated event
                // happened to set the flag again - and the windows already taken out
                // of the arriving set animated on that eventual retry, which is the
                // stutter that set is there to avoid.
                ApplyLayout();
                _layoutDirty = false;

                _layoutAllocation.Record(GC.GetAllocatedBytesForCurrentThread() - beforeLayout);
                _layoutDuration.Record(Ms(afterContexts, Stopwatch.GetTimestamp()));
            }

            afterLayout = Stopwatch.GetTimestamp();

            // Counted here rather than in Retarget: a layout pass retargets many
            // windows at once and that is one motion as far as the report is concerned.
            bool started = !wasAnimating && _animation.IsAnimating;
            if (started) _animationsStarted++;

            if (_animation.IsAnimating)
            {
                long beforeFrame = GC.GetAllocatedBytesForCurrentThread();

                // Reuse the timestamp at emission, after layout and focus. The tick's
                // opening timestamp backdated the frame by that work's full cost.
                MaybeAdvanceFrame(afterLayout);

                _frameAllocation.Record(GC.GetAllocatedBytesForCurrentThread() - beforeFrame);
            }

            afterFrame = Stopwatch.GetTimestamp();

            // Anything held back is due as soon as nothing is moving, which is
            // deliberately not the same as "a motion just ended". A pass can defer a
            // conceal and then take the last animating track away in the same pass -
            // there is then no motion left to end, the edge below never fires, and
            // the windows sit visible on a workspace that is not displayed until
            // something unrelated hides them. Asking the simpler question costs a
            // bool compare per tick and cannot strand anything.
            if (!_animation.IsAnimating) FlushDeferredConceal();
            afterFlush = Stopwatch.GetTimestamp();

            // A window veiled on arrival is shown the moment its placement is seen to
            // have landed. Asked every tick while anything is veiled - the wait is
            // shortened to a frame for it, see IdleWait - and nothing at all otherwise.
            MaybeUnveil();

            // Reported once per motion, not once per frame - an instrument that logs
            // at frame rate becomes the thing it is measuring.
            //
            // "started" is in the condition for the motion short enough to begin and
            // finish inside one tick, which never satisfies "was animating when the
            // tick opened" and so left its frame count to be added to whatever the
            // next motion reported.
            if ((wasAnimating || started) && !_animation.IsAnimating)
            {
                // Cleared so the next motion's first frame is emitted immediately
                // rather than waiting out a frame interval measured from the previous
                // motion, which could have ended minutes ago.
                _lastFrameTicks = 0;
                _framePacer.Reset();
                reported = ReportMotionEnded();
            }

            // Suspended means out of the way, and that has to be true of the periodic
            // work as well as the hooks. The focus border alone re-asserts itself
            // through DwmSetWindowAttribute five times a second; a monitor sync reads
            // the display configuration twice a second. Neither has any business
            // running while the user is in a game, and neither is needed - resuming
            // re-reads the monitors and the windows before doing anything else.
            if (!_suspended)
            {
                SettleArrivedWindows(now);
                afterSettle = Stopwatch.GetTimestamp();
                MaybeDetectNativeFullscreen(now);
                afterFullscreen = Stopwatch.GetTimestamp();
                MaybeSyncMonitors(now);
                afterMonitors = Stopwatch.GetTimestamp();
                MaybeRefreshFocusBorder(now);
                afterBorder = Stopwatch.GetTimestamp();
                MaybeSaveSession(now);
            }
        }
        catch (Exception ex)
        {
            // A daemon that dies leaves every managed window stranded, so the tick
            // never propagates. Anything unexpected is logged and the loop carries on.
            Log.Error(LogCategory.Wm, "tick failed", ex);
        }
        finally
        {
            long end = Stopwatch.GetTimestamp();
            double tickMs = (end - _lastTickTicks) * 1000.0 / Stopwatch.Frequency;

            _tickDuration.Record(tickMs);

            // Skipped on the tick that logged: see ReportMotionEnded.
            if (!reported)
                _tickAllocation.Record(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);

            if (tickMs >= SlowTickMs && Log.IsEnabled(LogLevel.Debug))
            {
                ReportSlowTick(
                    tickMs, keys, events, inbox,
                    Ms(now, afterKeys), Ms(afterKeys, afterEvents), Ms(afterEvents, afterInbox),
                    Ms(afterInbox, afterContexts), Ms(afterContexts, afterLayout), Ms(afterLayout, afterFrame),
                    Ms(afterFrame, afterFlush), Ms(afterFlush, afterSettle), Ms(afterSettle, afterFullscreen),
                    Ms(afterFullscreen, afterMonitors), Ms(afterMonitors, afterBorder), Ms(afterBorder, end));
            }
        }
    }

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    /// <summary>Lifts the veil from any arrived window; see <see cref="WindowCommitter.Veil"/>.</summary>
    private void MaybeUnveil()
    {
        if (_committer.VeiledCount == 0) return;

        _committer.UnveilDue(TimeSpan.FromMilliseconds(_config.ConcealUntilPlacedTimeoutMs));
    }

    /// <summary>A tick longer than this is written up, phase by phase.</summary>
    /// <remarks>
    /// <para>
    /// Twenty milliseconds: more than a frame at any rate the loop paces, so a tick
    /// this long has cost the motion at least one frame, and short enough to catch
    /// the stalls that matter - the ones that were found by their symptoms, a motion
    /// reported as "9 frames delivered of 35 due over 563 ms", and could not be
    /// attributed because the tick was timed as a whole.
    /// </para>
    /// <para>
    /// The report is the one place the tick builds a string, and it builds it only
    /// on a tick that has already blown its budget by a factor of three, so the
    /// allocation is noise against the thing being reported.
    /// </para>
    /// </remarks>
    private const double SlowTickMs = 20;

    /// <summary>Writes out where a slow tick spent its time.</summary>
    /// <remarks>
    /// Every phase, not only the slow one, because a stall is often two phases that
    /// each took half, and because the phases that took nothing say which calls were
    /// not involved. At debug level: the in-memory ring keeps debug entries whatever
    /// the file level, so <c>diagnose</c> carries the last few of these without
    /// anyone having turned anything up first.
    /// </remarks>
    private void ReportSlowTick(
        double tickMs, int keys, int events, int inbox,
        double keysMs, double eventsMs, double inboxMs, double contextsMs, double layoutMs, double frameMs,
        double flushMs, double settleMs, double fullscreenMs, double monitorsMs, double borderMs, double sessionMs)
    {
        Log.Debug(LogCategory.Wm,
            $"slow tick: {tickMs:F1} ms - keys {keysMs:F1} ({keys}), events {eventsMs:F1} ({events}), " +
            $"inbox {inboxMs:F1} ({inbox}), contexts {contextsMs:F1}, " +
            $"layout {layoutMs:F1} (commit {_lastCommitMs:F1}, focus {_lastFocusMs:F1}), " +
            $"frame {frameMs:F1}, flush {flushMs:F1}, settle {settleMs:F1}, fullscreen {fullscreenMs:F1}, " +
            $"monitors {monitorsMs:F1}, border {borderMs:F1}, session {sessionMs:F1}");
    }

    /// <summary>What the layout commit and the focus hand-off cost on the latest pass, for the slow-tick report.</summary>
    private double _lastCommitMs;
    private double _lastFocusMs;

    /// <summary>
    /// Emits an animation frame, but no faster than <see cref="FrameInterval"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The loop's wait is <c>MsgWaitForMultipleObjectsEx</c> with <c>QS_ALLINPUT</c>,
    /// so it returns on any queue activity and the interval it asks for is an upper
    /// bound, never a pace. Until the commit call stopped blocking, nothing noticed:
    /// the synchronous <c>SetWindowPos</c> waited on each target window's thread and
    /// that wait was, by accident, the frame clock.
    /// </para>
    /// <para>
    /// Removing the block removed the clock. The first run without it emitted frames
    /// at a p50 of 0.81 ms - about 1230 Hz against the 143 Hz asked for, roughly two
    /// and a half times as many frames as a motion should contain. Every one of those
    /// carries <c>SWP_NOCOPYBITS</c> and so tells the target to discard its client
    /// area and repaint. No application can do that a thousand times a second, and the
    /// visible result was a window whose geometry kept up while its content did not:
    /// bare grey where the content should be.
    /// </para>
    /// <para>
    /// So the pace is now explicit rather than a side effect of blocking on other
    /// people's message loops. The loop may still wake as often as it likes - it has
    /// keyboard and window events to service - but a frame is emitted only when one is
    /// actually due.
    /// </para>
    /// </remarks>
    private void MaybeAdvanceFrame(long now)
    {
        double frameMs = FrameInterval.TotalMilliseconds;

        // A first frame has no previous frame to be spaced from, and is emitted at
        // once: the motion has just been retargeted and the windows are still at their
        // old positions.
        bool first = _lastFrameTicks == 0;

        double sinceFrameMs = first
            ? 0
            : (now - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;

        double nowMs = ClockMilliseconds(now);
        if (!first && (_loop.HasHighResolutionFrameTimer
                ? _framePacer.Remaining(nowMs, frameMs) > 0
                : !IsFrameDue(sinceFrameMs, frameMs))) return;

        if (!first)
        {
            // Recorded here rather than per tick, so this is the interval between
            // frames that were actually committed - which is what a frame rate means.
            _frameInterval.Record(sinceFrameMs);
            _animatingMs += sinceFrameMs;
        }

        // Each newly scheduled track starts with one interval, so it moves on its
        // first frame without consuming time before it existed. Already-running
        // tracks get the whole elapsed interval, including missed frames. The engine
        // distinguishes them even when a layout retargets only some of the windows.
        AdvanceAnimation(sinceFrameMs, frameMs);

        _lastFrameTicks = now;
        _framePacer.Commit(nowMs, frameMs);
    }

    /// <summary>When the last animation frame was committed. Zero between motions.</summary>
    private long _lastFrameTicks;
    private FramePacer _framePacer;

    private static double ClockMilliseconds(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);

    /// <summary>
    /// Whether the millisecond-timeout fallback may commit another frame.
    /// </summary>
    /// <remarks>
    /// A floor on the interval, not a ceiling. The pump's wait is only ever an upper
    /// bound - it returns on any queue activity - so without this the frame rate is
    /// whatever the message traffic happens to be, which measured 1230 Hz against a
    /// 143 Hz target and flooded every window being moved with more repaint requests
    /// than it could serve.
    /// </remarks>
    /// <param name="sinceLastFrameMs">Time since the last committed frame.</param>
    /// <param name="frameMs">One frame, in milliseconds.</param>
    /// <remarks>
    /// <para>
    /// Allows a wake that lands up to <see cref="FrameSlackMs"/> early to count. The
    /// pump's timeout is whole milliseconds and a frame interval usually is not, and
    /// the pump is also woken by keyboard and window events that have nothing to do
    /// with the frame clock - during a workspace switch, constantly. Without the
    /// slack, a wake a fraction of a millisecond short is refused and the frame waits
    /// out another entire interval, which halves the rate rather than trimming it.
    /// </para>
    /// <para>
    /// Emitting a frame a fraction early costs a fraction of a frame and corrects
    /// itself on the next one, because the clock measures from the frame actually
    /// committed rather than from a fixed schedule.
    /// </para>
    /// </remarks>
    internal static bool IsFrameDue(double sinceLastFrameMs, double frameMs) =>
        sinceLastFrameMs >= frameMs - FrameSlackMs;

    /// <summary>
    /// How early a wake may be and still count as a frame.
    /// </summary>
    /// <remarks>
    /// One millisecond, which is the resolution the fallback can express a timeout in and
    /// the resolution <c>TimerResolution</c> asks the system scheduler for while
    /// anything is animating. Asking for finer than the clock beneath it can deliver
    /// is how the rate got halved in the first place.
    /// </remarks>
    private const double FrameSlackMs = 1.0;

    /// <remarks>
    /// <para>
    /// <see cref="LogCategory.Animation"/> is declared, named in the category guidance
    /// as where to look when motion stutters, and until now written to by nothing.
    /// </para>
    /// <para>
    /// Once per motion, not once per frame. At 144 Hz a per-frame line is 144 strings
    /// and 144 ring writes a second for as long as anything moves, which is an
    /// instrument that becomes the thing it is measuring.
    /// </para>
    /// </remarks>
    /// <returns>
    /// Whether anything was logged, so the caller can drop that tick's allocation
    /// sample. This is the one place in the tick that is *expected* to allocate - it
    /// builds a string - and a measurement of allocation that includes the allocation
    /// performed by the measurement answers a question nobody asked. One dropped
    /// sample per motion, out of a ring of four thousand, costs nothing.
    /// </returns>
    private bool ReportMotionEnded()
    {
        double animatingMs = _animatingMs;
        long delivered = _framesDelivered;

        // Frames the committer kept back from windows that had not applied the one
        // before. Counted all-time by the committer; the difference since the last
        // report is this motion's share.
        long withheldTotal = _committer.FramesWithheld;
        long withheld = withheldTotal - _framesWithheldAtLastReport;
        _framesWithheldAtLastReport = withheldTotal;

        // Reset first and unconditionally. Behind the level check these grew across
        // every motion of the session, so "delivered against due" stopped describing
        // a motion and started describing the whole run - and _animatingMs never
        // stopped growing.
        _animatingMs = 0;
        _framesDelivered = 0;

        if (!Log.IsEnabled(LogLevel.Debug)) return false;

        // Plus one because N frames span N-1 gaps, and the accumulated time is the
        // span from the first committed frame to the last. Without the correction
        // every motion reported a surplus of exactly one frame, which would have made
        // the ratio useless for spotting the dropped frames it exists to spot.
        //
        // Now that the frame clock enforces a floor on the interval, a surplus is no
        // longer possible and a deficit means frames were genuinely late.
        double due = FrameInterval.TotalMilliseconds > 0
            ? animatingMs / FrameInterval.TotalMilliseconds + 1
            : 0;

        Log.Debug(LogCategory.Animation,
            $"motion ended: {delivered} frames delivered of {due:F0} due " +
            $"over {animatingMs:F0} ms" +
            (withheld > 0 ? $"; {withheld} withheld from windows still applying the frame before" : ""));

        return true;
    }

    /// <summary>The committer's withheld-frame count as of the last motion report.</summary>
    private long _framesWithheldAtLastReport;

    /// <returns>How many keystrokes were taken from the ring, for the slow-tick report.</returns>
    private int DrainKeyboard()
    {
        if (_keyboard is null) return 0;

        int count = _keyboard.Drain(_keyScratch, _keyScratch.Length);

        for (int i = 0; i < count; i++)
        {
            KeyEvent key = _keyScratch[i];
            _keyScratch[i] = default;

            // The producer has already selected the actionable edge and repeat
            // policy. Looking up the current table here could execute a different
            // command after a mode/context transition or reload.
            if (key.Binding is not BoundShortcut captured) continue;
            Keybinding binding = captured.Binding;

            if (Log.IsEnabled(LogLevel.Debug))
                Log.Debug(LogCategory.Hook, $"{binding.Key.Display} -> {binding.Commands.Describe()}");

            // Before the commands run, so the announcement precedes its consequences on
            // the wire and names the mode the chord resolved in - which the chord itself
            // may be about to change. Built only for a listener: the record and its
            // list of names are an allocation per bound chord, and a desktop with nobody
            // subscribed should pay nothing for a feature it is not using.
            if (_ipc is { } ipc && ipc.HasSubscribers(BindingFiredTopic))
            {
                Publish(new WmResult(true, [new BindingFired(
                    binding.Key.Display,
                    captured.Mode,
                    [.. binding.Commands.Select(c => c.Name)])]));
            }

            // Each chord on its own: the keystrokes have already been taken out of the
            // ring, so one command that throws must not lose the chords typed after it.
            try
            {
                ref long gesture = ref _editGestures[key.VirtualKey];
                if (!key.IsRepeat || gesture == 0) gesture = ++_nextEditGesture;
                Execute(binding.Commands, gesture);
            }
            catch (Exception ex)
            {
                Log.Error(LogCategory.Command, $"{binding.Key.Display} -> {binding.Commands.Describe()} failed", ex);
            }
        }

        return count;
    }

    /// <summary>
    /// The topic <see cref="BindingFired"/> publishes on, held so the subscriber check
    /// above does not construct an event to read it.
    /// </summary>
    private static readonly string BindingFiredTopic = new BindingFired(string.Empty, null, []).Topic;

    /// <returns>How many events were taken from the queue, for the slow-tick report.</returns>
    private int DrainWindowEvents()
    {
        if (_winEvents is null) return 0;

        int count = _winEvents.Drain(_eventScratch, _eventScratch.Length);

        // Each event on its own, because the scratch array has already been emptied
        // from the source: an exception that escaped the loop would lose every event
        // after it - the Destroyed for a window that has just gone included, which
        // leaves a node in the tree for a window that is not there - and the tick's
        // own catch would log one failure and say nothing about the rest.
        for (int i = 0; i < count; i++)
        {
            try
            {
                HandleWindowEvent(_eventScratch[i]);
            }
            catch (Exception ex)
            {
                Log.Error(LogCategory.Window, $"handling {_eventScratch[i].Kind} for 0x{_eventScratch[i].Handle:X} failed", ex);
            }
        }

        return count;
    }

    /// <summary>Runs work queued by IPC threads, on the daemon thread.</summary>
    /// <returns>How many items were run, for the slow-tick report.</returns>
    private int DrainInbox()
    {
        (int ran, bool more) = _inbox.Drain(static ex => Log.Error(LogCategory.Ipc, "request handler failed", ex));
        // A producer can replenish the queue faster than it drains. Give keyboard,
        // window events and a due frame another turn, then continue without sleeping.
        if (more) _loop.Wake();
        return ran;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the daemon thread and awaits its result.
    /// </summary>
    internal Task<T> InvokeAsync<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        _inbox.Enqueue(() =>
        {
            try { completion.SetResult(work()); }
            catch (Exception ex) { completion.SetException(ex); }
        });

        // The pump waits rather than polls, so a request arriving from a pipe thread
        // has to say so or it sits in the inbox until some unrelated timeout expires.
        _loop.Wake();

        return completion.Task;
    }

    /// <summary>
    /// Decides whether a hidden window has actually gone away.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Applications that close to the system tray hide their window and keep running,
    /// so it is still a valid handle. Keeping it managed means the next layout reveals
    /// it, the window reappears, and the close button looks broken - which is exactly
    /// what WhatsApp does.
    /// </para>
    /// <para>
    /// The trap is that <c>EVENT_OBJECT_HIDE</c> also arrives when a window is
    /// minimised or destroyed, and komorebi's handler carries a comment saying so.
    /// Unmanaging on every hide would therefore drop a window the moment the user
    /// minimised it. Minimising is checked first for that reason: it has its own event
    /// and its own state, and this must not usurp either.
    /// </para>
    /// <para>
    /// komorebi is more cautious still - it unmanages only for applications on a
    /// curated tray list. That is more accurate and costs the user a config entry per
    /// application. Treating any foreign hide as a departure is the opposite trade:
    /// nothing to configure, and a window that hides itself transiently is re-managed
    /// on the show event that follows.
    /// </para>
    /// </remarks>
    private void HandleWindowHidden(nint handle)
    {
        // Ours. The workspace it lives on was switched away from.
        if (_committer.IsConcealing(handle)) return;

        // Gone for good.
        if (!Win32Window.Exists(handle))
        {
            TryUnmanage(handle, windowGone: true);
            return;
        }

        // Minimised, not dismissed. Windows sends this alongside the minimise event,
        // and a minimised window is still the user's - it keeps its place in the tree
        // and its slot in the layout.
        if (Win32Window.IsMinimised(handle)) return;

        TryUnmanage(handle);
    }

    private void HandleWindowEvent(WinEventNotification notification)
    {
        nint handle = notification.Handle;

        // Before everything, paused included: a context is an observation about the
        // desktop rather than an act of arranging it, and the windows it observes are
        // very often ones this method is about to decline to manage.
        ObserveForContexts(notification.Kind, handle);

        // Paused suspends window management: nothing is adopted, released, focused or
        // re-arranged while the user has asked Shubbak to leave the desktop alone.
        //
        // Destruction is the exception, because it is bookkeeping rather than
        // management. A window that has closed is gone whether we are paused or not,
        // and the event saying so arrives exactly once - dropping it would leave a dead
        // node in the tree with nothing left to reap it.
        //
        // Keybindings deliberately keep working. The command that resumes is one of
        // them, and a pause that cannot be undone from the keyboard is a trap.
        if (_wm.IsPaused && notification.Kind != WinEventKind.Destroyed) return;

        // LOCATIONCHANGE used to be excluded here by name: S4 measured 122 of them per
        // second from a single dragged window, and logging them would drown everything
        // else while slowing the very thing being diagnosed. It is no longer subscribed
        // to at all, so there is nothing left to exclude.
        if (Log.IsEnabled(LogLevel.Trace))
        {
            Log.Trace(LogCategory.Window,
                $"{notification.Kind} 0x{handle:X} \"{Win32Window.GetTitle(handle).Truncate(48)}\"");
        }

        switch (notification.Kind)
        {
            case WinEventKind.Created:
            case WinEventKind.Shown:
            case WinEventKind.Uncloaked:
                // A window Shubbak already manages coming back on screen without being
                // asked. Applications do this - a Teams meeting window was the
                // reported case - and nothing else notices, because a layout pass
                // only runs when something changes and this changed nothing Shubbak
                // knows about. Until it is put back it sits over whichever workspace
                // is displayed, which reads as the window belonging to that workspace
                // and the bar reporting it wrongly.
                //
                // Asking for a layout pass rather than concealing it here, because
                // this is also what a taskbar click looks like on its way in: the
                // shell brings the window back and then gives it the foreground. Both
                // events are in this drain, so by the time the pass runs the
                // foreground has been followed and the workspace switched - and the
                // pass then finds the window displayed and leaves it alone. Deciding
                // here would race the two and lose the click.
                if (_windows.TryGet(handle, out WindowNode? reappeared))
                {
                    if (!reappeared.IsOnADisplayedWorkspace) _layoutDirty = true;
                    break;
                }

                // Coming out of the tray is the evidence that was missing at startup,
                // so a window set aside then gets another look now.
                _windows.NoLongerSetAside(handle);
                TryManage(handle);
                break;

            case WinEventKind.Destroyed:
                TryUnmanage(handle, windowGone: true);
                break;

            case WinEventKind.Cloaked:
                // Shubbak conceals inactive workspaces by cloaking, and the shell
                // reports that straight back as an ordinary cloak event. Unmanaging on
                // it would drop every window on the workspace just left, so switching
                // back would find nothing to reveal and the windows would be stranded.
                //
                // The Hidden case below has carried the equivalent guard for a long
                // time. This one did not need it while cloaking silently failed for
                // every window Shubbak managed; now that it works, it does.
                if (!_committer.IsConcealing(handle)) TryUnmanage(handle);
                break;

            case WinEventKind.Hidden:
                HandleWindowHidden(handle);
                break;

            case WinEventKind.TitleChanged:
                if (_windows.TryGet(handle, out WindowNode? titled))
                {
                    Publish(_wm.UpdateTitle(titled, Win32Window.GetTitle(handle)));

                    // on="title-change" rules parsed and were then dispatched from
                    // nowhere, so a rule written against a title that only appears
                    // once the application has loaded - a document name, a call in
                    // progress - silently never ran.
                    if (_rules.HasRulesFor(RuleTrigger.OnTitleChange))
                        ApplyRules(titled, ToAttributes(handle), RuleTrigger.OnTitleChange);
                    break;
                }

                // Not managed yet - so this may be the moment it becomes eligible.
                // Store apps and other late-loading windows are created before they
                // have a title, and an untitled top-level window is rejected: they
                // are overwhelmingly splash screens and invisible helpers.
                //
                // Without this, such a window is judged once, at its least ready, and
                // never looked at again. Settings opened with Win+I stayed unmanaged
                // until it was closed and reopened - by which time the window already
                // existed and passed on the first try, which is what made it look
                // like an intermittent fault rather than a race.
                //
                // Minimised windows are excluded, which is komorebi's lesson rather
                // than ours: they hit a case where Firefox renamed a minimised window
                // as YouTube autoplayed, and treating that as an arrival pulled the
                // window back onto the screen.
                if (!Win32Window.IsMinimised(handle)) TryManage(handle);
                break;

            case WinEventKind.Foreground:
                if (_windows.TryGet(handle, out WindowNode? focused))
                {
                    if (IsOwnActivationOfANoFocusArrival(handle))
                    {
                        // A window a rule said no-focus to, activating itself a beat
                        // after it arrived, as a freshly launched program does. Not
                        // the user's choice, so not followed: the tree's is asserted
                        // once more instead.
                        PutFocusBackAfter(handle);
                    }
                    else if (ShouldFollowForeground(focused, WindowCommitter.IsConcealed(handle)) &&
                        !ReferenceEquals(_wm.FocusedWindow, focused))
                    {
                        Publish(_wm.FocusWindow(focused));

                        // on="focus" rules, likewise dispatched from nowhere until now.
                        if (_rules.HasRulesFor(RuleTrigger.OnFocus))
                            ApplyRules(focused, ToAttributes(handle), RuleTrigger.OnFocus);
                    }
                }
                else
                {
                    TryManage(handle);
                }

                // Something else has the foreground now, which deactivates the window
                // that had it - and a window that repaints on deactivation clears the
                // border Shubbak put on it. Putting it back here rather than waiting
                // for the heal timer is the difference between a border that flickers
                // whenever a launcher opens over it and one that does not.
                //
                // Does nothing when focus genuinely moved: that case is two windows'
                // worth of work and is handled above.
                if (_config.Effects.Enabled) ReassertFocusBorder();
                break;

            case WinEventKind.MinimiseStart:
                if (_windows.TryGet(handle, out WindowNode? minimising))
                    Publish(_wm.SetWindowState(minimising, WindowState.Minimised));
                break;

            case WinEventKind.MinimiseEnd:
                // Back to what it was - floating stays floating - not to tiling
                // regardless, which is what this wrote for as long as it existed.
                //
                // Only from Minimised. The event is Windows's word for "no longer
                // minimised", and it also arrives when a window is maximised - the
                // shell's transitions are not as tidy as their names - so a window the
                // tree had just made Maximised was restored to tiling by this, in the
                // same frame the committer zoomed it. Maximised has its own detection.
                if (_windows.TryGet(handle, out WindowNode? restoring))
                {
                    if (restoring.State == WindowState.Minimised)
                        Publish(_wm.RestoreFromAway(restoring));
                    else if (Log.IsEnabled(LogLevel.Debug))
                        Log.Debug(LogCategory.Window, $"0x{handle:X} MINIMIZEEND while {restoring.State}; ignored");
                }

                break;

            case WinEventKind.MoveSizeStart:
                // The starting geometry is what distinguishes a move from a resize,
                // and a real drag from a click on a title bar. Measured as a visible
                // frame, in the terms the layout speaks and HandleUserMove compares
                // against; see there for what the raw rectangle did.
                if (_windows.IsManaged(handle)) _dragOrigin[handle] = WindowCommitter.VisibleBounds(handle);
                break;

            case WinEventKind.MoveSizeEnd:
                HandleUserMove(handle);
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// Handles the user finishing a drag or resize with the mouse.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three outcomes, decided by comparing the geometry against what it was when the
    /// drag started:
    /// </para>
    /// <list type="bullet">
    ///   <item><b>Floating</b> - the new geometry is simply adopted.</item>
    ///   <item><b>Resized</b> - the new size is converted back into the tree's size
    ///   ratios, so dragging a border behaves as it does in any tiling manager.</item>
    ///   <item><b>Moved</b> - resolved against the tree: dropping on the middle of
    ///   another window swaps them, dropping near an edge inserts beside it.</item>
    /// </list>
    /// <para>
    /// A drag that resolves to nothing simply relayouts, putting the window back -
    /// which is honest, because the alternative is guessing.
    /// </para>
    /// </remarks>
    private void HandleUserMove(nint handle)
    {
        if (!_windows.TryGet(handle, out WindowNode? window)) return;

        Rect before = _dragOrigin.TryGetValue(handle, out Rect recorded) ? recorded : window.Rect;
        _dragOrigin.Remove(handle);

        // The visible frame, not GetWindowRect. A layout rectangle is a visible frame,
        // and so is window.Rect, which is what the resize below is measured against;
        // the raw rectangle is about fourteen pixels wider and seven taller for the
        // shadow. Compared raw against the tile, every drag was read as having also
        // grown the window seven pixels downwards - and in a spiral of two, where a
        // window already has the whole height, a height of "the whole and seven more"
        // was a share above one, clamped to the most a child may have, and the one
        // ratio that sizes a spiral window in both directions. A border nudged
        // inwards by a few pixels gave the window almost the entire screen.
        //
        // Measured the same way at MoveSizeStart, and window.Rect is the fallback
        // when that was missed, so the move-or-resize question is asked of like and
        // like: a raw end against a visible start read a plain move as a resize.
        Rect after = WindowCommitter.VisibleBounds(handle);

        if (window.State == WindowState.Floating)
        {
            // Recorded as a visible frame, because that is what a layout rectangle is
            // and FloatingRect is fed straight back to the layout. GetWindowRect
            // includes the shadow, and the commit path adds the shadow on the way out,
            // so storing the raw value grew the window by its own shadow - about
            // fourteen pixels of width - every single time it was dragged.
            window.FloatingRect = after;

            // Forgotten so the recorded position is what the next pass compares
            // against; without it the skip check would still be holding the rectangle
            // Shubbak last chose rather than the one the user just made.
            _committer.Forget(handle);
            return;
        }

        if (!window.IsTiled)
        {
            _layoutDirty = true;
            return;
        }

        if (DragResolver.IsResize(before, after))
        {
            Publish(_wm.ResizeFromDrag(window, after));
            _layoutDirty = true;
            return;
        }

        if (!DragResolver.IsMove(before, after))
        {
            // A click on a title bar, not a drag. Nothing to do beyond letting the
            // next layout pass put the window back where it belongs.
            _layoutDirty = true;
            return;
        }

        // The cursor, not the window's corner: the user grabbed the title bar at an
        // arbitrary offset, so the window's top-left may be far from where they are
        // pointing.
        if (Win32Window.GetCursorPosition() is not { } cursor)
        {
            _layoutDirty = true;
            return;
        }

        WmResult result = _wm.DropWindow(window, cursor.X, cursor.Y);
        Publish(result);

        if (Log.IsEnabled(LogLevel.Debug))
        {
            Log.Debug(LogCategory.Window,
                result.Succeeded
                    ? $"dropped \"{window.Identity.Title.Truncate(32)}\" at {cursor.X},{cursor.Y}"
                    : $"drop rejected: {result.RejectionReason}");
        }

        _layoutDirty = true;
    }

    // ---- window lifecycle --------------------------------------------------

    private string? TryManage(nint handle, bool forced = false, bool exactSessionMatch = false)
    {
        // Already ours, whoever asked. Everything below assumes the window is not in
        // the tree yet.
        if (_windows.IsManaged(handle)) return null;

        forced |= _windows.OverrideFor(handle) == WindowManagementMode.Managed;

        // A verdict already reached - refused by a rule, or set aside at startup - is
        // not revisited on every one of the many events a window raises. Asking by
        // hand overrules it, which is the whole point of toggle-managed.
        if (!forced && _windows.AlreadyDecided(handle))
            return _windows.ExclusionFor(handle)?.Reason ?? "This window has been left unmanaged.";

        if (!PassesFilter(handle, forced, out string? refusal)) return refusal;

        WindowAttributes attributes = ToAttributes(handle);

        if (!forced && _rules.IgnoringRule(attributes) is { } ignoring)
        {
            // Remembered, so the same window is not re-evaluated on every one of the
            // many events it will generate over its lifetime.
            WindowExclusion exclusion = WindowExclusion.ByRule(ignoring);
            _windows.Exclude(handle, exclusion);

            Log.Debug(LogCategory.Rule,
                $"ignoring 0x{handle:X} \"{attributes.Title.Truncate(40)}\" ({attributes.ProcessName}): " +
                $"rule \"{ignoring.Name}\" (line {ignoring.Span.Start.Line})");

            return exclusion.Reason;
        }

        WindowNode window = BuildNode(handle);

        // A saved session wins during the initial adoption pass, so a restart puts
        // windows back where they were rather than piling them onto whichever
        // workspace happens to be active.
        bool concealed = _restoring && WindowCommitter.IsConcealed(handle);
        WorkspaceNode? remembered = _restoring
            ? RestoredWorkspaceFor(window, requireHandleMatch: concealed || exactSessionMatch)
            : null;

        // The first startup pass reserves surviving windows' own entries before any
        // newly opened window can borrow one through the visible-placement fallback.
        if (exactSessionMatch && remembered is null) return "No exact session entry claims this window.";

        if (!ClaimIfConcealed(handle, window, remembered, concealed))
            return "The concealed window could not be claimed from the saved session.";

        WorkspaceNode? workspace = remembered ?? WorkspaceFor(handle);

        // The state detected above, and the one the session remembered, are passed
        // through rather than left on the node: adoption used to overwrite whatever
        // was there with the configured default.
        WindowState detected = window.State;

        // Who had focus before the window arrived, for a rule that says no-focus.
        WindowNode? focusedBefore = _wm.FocusedWindow;

        WmResult adoption = _wm.ManageWindow(window, workspace, detected);

        if (!adoption.Succeeded)
        {
            // Not in the tree, so no placement is ever computed for it, and the guard
            // at the top of this method means we never look at it again. Recording it
            // as managed would leave it on screen at its original position for the
            // life of the process, on top of everything the layout does control.
            Log.Warn(LogCategory.Window,
                $"not managing 0x{handle:X} \"{attributes.Title.Truncate(40)}\": " +
                $"{adoption.RejectionReason ?? "no workspace available"}");

            string reason = adoption.RejectionReason ?? "No workspace is available.";
            _windows.Exclude(handle, new WindowExclusion(reason, "adoption failed"));
            return reason;
        }

        _windows.Adopt(handle, window);
        Publish(adoption);

        Log.Info(LogCategory.Window,
            $"managed 0x{handle:X} \"{attributes.Title.Truncate(40)}\" " +
            $"({attributes.ProcessName}) [{attributes.ClassName}] {window.State} " +
            $"-> workspace {window.Workspace?.Name ?? "?"}");

        ApplyRules(window, attributes, RuleTrigger.OnManage);

        // A rule that says no-focus: the window is managed and placed, and focus goes
        // back to where it was. Managing gives the new window focus, since that is what
        // a window somebody opened wants; a window that arrives on its own - a
        // notification, a chat that pops when a message lands, a background updater -
        // wants the opposite, and the only remedy was a rule that moved it to another
        // workspace. The window manager's foreground pass then puts the keyboard back
        // where the tree says, so the arrival does not steal it either.
        if (_rules.SaysNoFocus(attributes) && focusedBefore is not null && focusedBefore.Workspace is not null &&
            !ReferenceEquals(focusedBefore, window))
        {
            Publish(_wm.FocusWindow(focusedBefore));

            // Remembered, because this is not the end of it: the program will take the
            // foreground itself a moment from now, and that has to be read as its own
            // doing rather than followed. See NoFocusArrival.
            _noFocusArrivals[handle] = Stopwatch.GetTimestamp();

            Log.Debug(LogCategory.Window, $"no-focus: focus stays with 0x{focusedBefore.Handle:X} after 0x{handle:X} arrived");
        }

        _layoutDirty = true;
        return null;
    }

    /// <summary>
    /// Whether the built-in filter, and any rule allowed to overrule it, let this
    /// window through.
    /// </summary>
    private bool PassesFilter(nint handle, bool forced, out string? refusal)
    {
        refusal = null;
        // Concealed windows are considered only during the initial adoption pass, and
        // even then only to be reconciled against the session below.
        ManageDecision decision = WindowFilter.Evaluate(handle, concealedAreEligible: _restoring);

        if (decision.Manageable) return true;

        if (forced)
        {
            // Asked for by hand. Only the rules that keep the desktop itself out are
            // absolute; everything else is a heuristic the user is entitled to overrule.
            if (WindowFilter.CanBeOverridden(decision.Reason)) return true;

            Log.Warn(LogCategory.Window, $"refusing to manage 0x{handle:X}: {decision.Explain()}");
            refusal = decision.Explain();
            return false;
        }

        // Attributes are built here rather than at the top of adoption because reading
        // them costs a process handle, and the overwhelming majority of windows are
        // rejected without ever needing them. Paying that only for the rejections a
        // rule is allowed to overturn keeps the common path as cheap as it was.
        if (WindowFilter.CanBeOverridden(decision.Reason) && _rules.ShouldForceManage(ToAttributes(handle)))
        {
            Log.Debug(LogCategory.Rule,
                $"managing 0x{handle:X} \"{Win32Window.GetTitle(handle).Truncate(40)}\" " +
                $"despite {decision.Explain()}: a rule asked for it");

            return true;
        }

        // At trace level this is the answer to "why is that window floating?", recorded
        // as it happens rather than reconstructed afterwards. The class is included
        // because it is what a rule has to match on, and transient windows - shell
        // flyouts especially - are gone long before anything can be pointed at them.
        // Said out loud, once, and only for this reason. Every other exclusion is
        // either obviously right or something a rule can express, and belongs at trace
        // with the rest. This one is a window the user can see, that looks exactly
        // like something Shubbak should be tiling, and no rule can fix it: the refusal
        // comes from the system, not from the window manager.
        //
        // Two ways past it, and the second is why "GlazeWM manages Task Manager and
        // Shubbak does not" is a fair complaint rather than a misunderstanding.
        // GlazeWM ships a manifest with uiAccess="true", which grants the right to
        // drive higher-integrity windows while still running as the user - the same
        // privilege a screen reader uses. Windows only honours it for a binary that is
        // Authenticode signed and installed under %ProgramFiles%, both of which
        // GlazeWM satisfies and neither of which a build running out of a source tree
        // does. Until Shubbak is signed and installed the same way, elevation is the
        // only route.
        if (decision.Reason == ExclusionReason.Elevated && _elevatedSkipsReported < 1)
        {
            _elevatedSkipsReported++;

            Log.Info(LogCategory.Window,
                $"not managing \"{Win32Window.GetTitle(handle).Truncate(40)}\": it runs at a " +
                "higher integrity level than Shubbak, so Windows refuses to move its windows. " +
                "Start Shubbak elevated to tile them. The alternative is a signed build " +
                "installed under Program Files with uiAccess in its manifest, which is how " +
                "GlazeWM does it without elevating. Reported once per run.");
        }

        if (Log.IsEnabled(LogLevel.Trace))
        {
            Log.Trace(LogCategory.Window,
                $"skip 0x{handle:X} \"{Win32Window.GetTitle(handle).Truncate(40)}\" " +
                $"[{Win32Window.GetClassName(handle)}]: {decision.Explain()}");
        }

        refusal = decision.Explain();
        return false;
    }

    /// <summary>How many elevated windows have been reported at info level.</summary>
    /// <remarks>
    /// One is enough to answer the question. Every window of an elevated application
    /// hits this, and several of them are transient - saying it per window would turn
    /// an explanation into noise.
    /// </remarks>
    private int _elevatedSkipsReported;

    /// <summary>Builds the tree node for a window about to be adopted.</summary>
    private WindowNode BuildNode(nint handle)
    {
        var window = new WindowNode(handle, Win32Window.BuildIdentity(handle))
        {
            State = WindowFilter.InitialStateFor(handle, _config.InitialWindowState),
        };

        // A window that starts floating has no remembered position, and the layout
        // engine treats a floating window's rectangle as the user's to keep - so
        // without this it would be "kept" at the origin with no size, and the window
        // would be flung into the corner the instant it appeared.
        //
        // Dialogs are the case that matters: Win+R and Save boxes size themselves to
        // their content, which is precisely why they are not tiled.
        if (window.State == WindowState.Floating)
        {
            // Visible frame, matching what the layout means by a rectangle. See the
            // same conversion in HandleUserMove.
            Rect bounds = WindowCommitter.VisibleBounds(handle);
            if (!bounds.IsEmpty) window.FloatingRect = bounds;
        }

        return window;
    }

    /// <summary>
    /// Decides what becomes of a window that is still concealed as it is adopted.
    /// </summary>
    /// <returns>Whether adoption should continue.</returns>
    private bool ClaimIfConcealed(nint handle, WindowNode window, WorkspaceNode? remembered, bool concealed)
    {
        ConcealedVerdict verdict = JudgeConcealed(
            restoring: _restoring,
            concealed: concealed,
            claimedBySession: remembered is not null,
            revived: _revived,
            revivalBudget: _revivalBudget);

        switch (verdict)
        {
            case ConcealedVerdict.LeaveAlone:
                _windows.SetAside(handle);

                if (Log.IsEnabled(LogLevel.Debug))
                {
                    Log.Debug(LogCategory.Window,
                        $"leaving concealed 0x{handle:X} \"{window.Identity.Title.Truncate(40)}\" " +
                        "alone for now: no session entry claims it");
                }

                return false;

            case ConcealedVerdict.TooManyRevived:
                Log.Error(LogCategory.Window,
                    $"refusing to revive 0x{handle:X}: already revived {_revived} window(s) " +
                    $"for a session of {_revivalBudget}. This is a bug - please report it.");

                _windows.Exclude(handle, new WindowExclusion(
                    "Startup recovery reached the number of windows claimed by the saved session.",
                    "recovery limit reached"));
                return false;

            case ConcealedVerdict.Revive:
                // Claimed, but not revealed here. Whether this window belongs on screen
                // is the layout's decision, and the layout has not run yet - the first
                // pass is on the first tick, after the hooks are installed and the
                // startup commands have been shell-executed.
                //
                // Un-cloaking it now put every remembered window on the desktop at once,
                // stacked at whatever positions they had last run, until that first pass
                // hid the ones belonging to other workspaces again. Leaving it concealed
                // avoids that flash. Ownership is recorded now so resume and shutdown
                // can still recognise and undo it before the workspace is ever shown.
                _committer.AdoptConcealment(handle);
                _revived++;

                Log.Info(LogCategory.Window,
                    $"claimed concealed 0x{handle:X} \"{window.Identity.Title.Truncate(40)}\" " +
                    $"-> workspace {remembered!.Name}");

                return true;

            case ConcealedVerdict.Adopt:
            default:
                return true;
        }
    }

    /// <summary>What becomes of a window that is concealed as adoption reaches it.</summary>
    internal enum ConcealedVerdict
    {
        /// <summary>Not concealed, or not a restore. Carry on.</summary>
        Adopt,

        /// <summary>Concealed and unclaimed: not ours to reveal, for now.</summary>
        LeaveAlone,

        /// <summary>Claimed, but by more windows than the session can account for.</summary>
        TooManyRevived,

        /// <summary>Claimed by the session, and within budget.</summary>
        Revive,
    }

    /// <summary>
    /// Whether a concealed window should be revived, set aside, or refused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A window still concealed at this point was concealed by whoever ran last - us,
    /// before a crash or a kill. It is revived only when the session names it. Without
    /// that evidence it belongs to the application that hid it: a tray host, a
    /// message-only helper, a media-key listener. A desktop carries dozens.
    /// </para>
    /// <para>
    /// The claim is tested against the session match deliberately, and not against the
    /// resolved workspace. An earlier version checked the latter, which falls back to a
    /// real workspace and so is never null - the guard never fired, and startup
    /// revealed eighty-four background windows on an ordinary desktop.
    /// </para>
    /// <para>
    /// The budget exists not because the claim check is expected to fail, but because
    /// it already did once. The session cannot justify reviving more windows than it
    /// remembers, so exceeding that is proof of a logic error, and the damage is
    /// visible to the user immediately. Refusing costs a window that stays concealed;
    /// not refusing carpets the desktop.
    /// </para>
    /// </remarks>
    internal static ConcealedVerdict JudgeConcealed(
        bool restoring,
        bool concealed,
        bool claimedBySession,
        int revived,
        int revivalBudget)
    {
        if (!restoring || !concealed) return ConcealedVerdict.Adopt;
        if (!claimedBySession) return ConcealedVerdict.LeaveAlone;
        if (revived >= revivalBudget) return ConcealedVerdict.TooManyRevived;

        return ConcealedVerdict.Revive;
    }

    /// <summary>
    /// Lets go of a window.
    /// </summary>
    /// <param name="handle">The window.</param>
    /// <param name="exclusion">
    /// The rule responsible for a release, when there is one. Manual overrides are
    /// kept separately and survive temporary hiding as well as a release.
    /// </param>
    /// <param name="windowGone">
    /// True for a destroyed window or a handle that now names another process's
    /// window. Forget the old bookkeeping without restoring or decorating its successor.
    /// </param>
    private void TryUnmanage(nint handle, WindowExclusion? exclusion = null, bool windowGone = false)
    {
        if (_windows.Release(handle, exclusion, forgetOverride: windowGone) is not { } window) return;

        if (ReferenceEquals(_borderedWindow, window)) _borderedWindow = null;

        // The border is drawn on the window's own frame, so letting go of the window
        // without clearing it leaves Shubbak's mark on something it no longer controls.
        // It stayed lit for the life of the window, which is precisely the opposite of
        // the signal it exists to give.
        if (!windowGone && _config.Effects.Enabled && Win32Window.Exists(handle))
            WindowActions.ClearBorderColour(handle);

        // Brought back into view before it is forgotten, undoing what concealed it. A
        // window on an inactive workspace is cloaked by Shubbak, and a release that
        // forgot it while cloaked left a process running with no window anywhere - not
        // in Alt+Tab, not on the taskbar, not on any workspace. Releasing by hand never
        // hit it, because the foreground window is by definition on show; a rule
        // taking effect at reload hit it every time the window was somewhere else.
        //
        // Restore rather than Reveal: the concealment is undone whatever else the
        // window is doing, minimised included, and nothing happens to a window this
        // instance did not conceal - one its application hid itself, to the tray, say,
        // is released without being fought over.
        if (!windowGone) _ = _committer.Restore(handle);

        _committer.Forget(handle);
        _settling.Remove(handle);
        _maximiseGrace.Remove(handle);
        _noFocusArrivals.Remove(handle);
        _animation.Remove(window.Handle);
        _dragOrigin.Remove(handle);
        Publish(_wm.UnmanageWindow(window));

        Log.Info(LogCategory.Window,
            $"unmanaged 0x{handle:X} \"{window.Identity.Title.Truncate(40)}\"");

        _layoutDirty = true;
    }

    /// <summary>
    /// Who is listening to what, for the report: <c>(signal: 3, window.focused: 2, ...)</c>.
    /// </summary>
    /// <remarks>
    /// The one line that answers "why does my palette key do nothing" - no subscriber
    /// to <c>signal</c> - and "is the bar paying for a topic it does not read". Topics
    /// nobody asked for are left out, and a client that asked for everything is
    /// counted once as such rather than under every topic.
    /// </remarks>
    private string DescribeSubscribers()
    {
        if (_ipc is null) return string.Empty;

        (IReadOnlyDictionary<string, int> byTopic, int toEverything) = _ipc.SubscriberCounts();

        if (byTopic.Count == 0 && toEverything == 0) return string.Empty;

        // Sorted by name so two reports read alike; a plain loop rather than LINQ,
        // since this is the only place these generic shapes would be instantiated
        // and NativeAOT pays for each one in the binary.
        string[] topics = [.. byTopic.Keys];
        Array.Sort(topics, StringComparer.Ordinal);

        var text = new System.Text.StringBuilder(" (subscribed - ");

        foreach (string topic in topics)
            text.Append(topic).Append(": ").Append(byTopic[topic]).Append(", ");

        if (toEverything > 0) text.Append("everything: ").Append(toEverything).Append(", ");

        text.Length -= 2;
        return text.Append(')').ToString();
    }

    /// <summary>
    /// Builds a diagnostic report describing the live window manager.
    /// </summary>
    /// <remarks>
    /// Must be called on the daemon thread: it walks the tree.
    /// </remarks>
    internal string BuildDiagnosticReport(string reason)
    {
        double medianTickInterval = _tickInterval.Percentile(0.5);
        var report = new DiagnosticReport(reason).AddEnvironment();

        report.AddSection("Window manager", string.Join('\n', new[]
        {
            $"- **Monitors**: {_wm.Root.Monitors.Count}",
            $"- **Workspaces**: {_wm.Root.AllWorkspaces().Count()}",
            $"- **Managed windows**: {_windows.ManagedCount}",
            $"- **Ignored windows**: {_windows.ExcludedCount}",
            $"- **Cached window icons**: {Icons.Count} entries, {Icons.RetainedBytes} pixel bytes",
            $"- **Focused**: {_wm.FocusedWindow?.Identity.Title ?? "(none)"}",
            $"- **Binding mode**: {_wm.BindingMode ?? "(default)"}",
            $"- **Paused**: {_wm.IsPaused}",

            // Read at report time rather than cached, because the interesting answer
            // only exists while a game is running - and nobody reads a report then.
            // Run `shubbak diagnose` from a second machine, or alt-tab out and look at
            // the log, to find out what a given game reports here.
            //
            // What this can and cannot see is documented on UserActivity. Briefly: a
            // Direct3D exclusive-fullscreen game is caught reliably, a borderless
            // windowed one is indistinguishable from any other window and is not.
            $"- **User activity**: {(_activityProbe.Current is { } activity ? activity.ToString() : "not asked yet")}",

            // The answer to "why will that window not tile" when nothing is wrong
            // with the window. Stated as a capability rather than as elevation,
            // because there are two ways to have it and only one of them involves
            // running as administrator.
            $"- **Can move elevated windows**: {Win32Privilege.CanDriveHigherIntegrity}" +
            $" (uiAccess {Win32Privilege.HasUiAccess}, elevated {Win32Privilege.IsElevated})",

            $"- **Animating**: {_animation.ActiveCount}",

            // Opt-in, so the report says whether it is on - a window that appears late
            // reads as a slow launch, and this is the setting that would be making it so.
            $"- **Conceal until placed**: {(_config.ConcealUntilPlaced ? $"on (timeout {_config.ConcealUntilPlacedTimeoutMs} ms, {_committer.VeiledCount} veiled now)" : "off")}",

            // Stated as the hooks rather than as a flag, because "is Shubbak really
            // out of the way" is the question somebody about to play a game is
            // actually asking, and a boolean named "suspended" asks them to trust that
            // it means what they hope.
            $"- **Keyboard hook**: {(_keyboard is null ? "released" : "installed")}",
            $"- **Window event hooks**: {(_winEvents is null ? "released" : "installed")}",
            $"- **Suspended**: {_suspended}" +
                (_resumeHotKey.IsRegistered ? $" (resume with {_resumeHotKey.Display})" : string.Empty),
            $"- **Paused**: {_wm.IsPaused}",

            $"- **Keybindings**: {_config.Keybindings.Count}",
            $"- **Rules**: {_config.Rules.Count}",
            $"- **IPC clients**: {_ipc?.ClientCount ?? 0}" + DescribeSubscribers(),
        }));

        report.AddSection("Performance", string.Join('\n', new[]
        {
            $"- **Uptime**: {TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - _startedTicks) / (double)Stopwatch.Frequency):hh\\:mm\\:ss}",
            $"- **Ticks**: {_tickInterval.Offered}",

            // The number that says whether the loop runs at the rate it asks for. It
            // asks for 8 ms; a plain sleep is rounded up to the system timer
            // resolution, so this is the only honest answer.
            //
            // Over the most recent samples rather than the whole run, and said so
            // explicitly: these once described the first four thousand ticks and then
            // never moved, so a daemon up for an hour was quoting its own startup.
            $"- **Tick interval** (last {_tickInterval.Count}): p50 {medianTickInterval:F2} ms, " +
            $"p99 {_tickInterval.Percentile(0.99):F2} ms, max {_tickInterval.Max:F2} ms all-time " +
            $"(~{(medianTickInterval > 0 ? 1000.0 / medianTickInterval : 0):F0} Hz)",

            $"- **Tick duration** (last {_tickDuration.Count}): p50 {_tickDuration.Percentile(0.5):F2} ms, " +
            $"p99 {_tickDuration.Percentile(0.99):F2} ms, max {_tickDuration.Max:F2} ms all-time",

            $"- **Ticks over 6.94 ms budget**: {_tickDuration.CountOver(6.94)} of the last {_tickDuration.Count}",

            // The two calls a layout pass makes into other processes' threads, timed
            // apart so a slow pass can be blamed on one of them from here. Both used
            // to wait on the target's thread and both now post; either reading in
            // milliseconds rather than microseconds means a window is being waited on
            // again.
            $"- **Layout pass** (last {_layoutDuration.Count}): p50 {_layoutDuration.Percentile(0.5):F2} ms, " +
            $"p99 {_layoutDuration.Percentile(0.99):F2} ms, max {_layoutDuration.Max:F2} ms all-time",

            $"- **Layout commit** (last {_commitDuration.Count}): p50 {_commitDuration.Percentile(0.5):F2} ms, " +
            $"p99 {_commitDuration.Percentile(0.99):F2} ms, max {_commitDuration.Max:F2} ms all-time",

            $"- **Focus hand-off** (last {_focusDuration.Count}): p50 {_focusDuration.Percentile(0.5):F2} ms, " +
            $"p99 {_focusDuration.Percentile(0.99):F2} ms, max {_focusDuration.Max:F2} ms all-time",

            // Placements posted and not yet seen to arrive. Non-zero on a desktop that
            // has been still for a second means a window is refusing the rectangle it
            // was given - a minimum size, usually - and is being trusted at its target
            // until the committer's grace lapses.
            $"- **Placements in transit**: {_committer.InTransitCount}",
            $"- **Waits**: {_loop.WaitsTimedOut} ran out, {_loop.WaitsInterrupted} cut short " +
            "by a message or signal",

            // The contrast that makes the pacing figure legible: this is what the
            // default 15.625 ms granularity looks like, measured on the same machine
            // at the same time, with the fine timer deliberately released because
            // nothing is moving. Reported together with the pacing waits, these
            // dominated and made animation frames appear twelve milliseconds late.
            $"- **Wake overshoot while idle** (last {_loop.WakeOvershootIdle.Count}): " +
            $"p50 {_loop.WakeOvershootIdle.Percentile(0.5):F2} ms, " +
            $"p99 {_loop.WakeOvershootIdle.Percentile(0.99):F2} ms",

            $"- **Allocated per tick** (last {_tickAllocation.Count}): p50 {_tickAllocation.Percentile(0.5):F0} B, " +
            $"p99 {_tickAllocation.Percentile(0.99):F0} B, max {_tickAllocation.Max:F0} B all-time",

            // Split so the total can be attributed. Bursty allocation on this thread
            // fits the layout pass, the event drain and the log calls equally well, and
            // a figure that cannot say which is not worth optimising against.
            $"  - drain p99 {_drainAllocation.Percentile(0.99):F0} B, max {_drainAllocation.Max:F0} B " +
            $"({_drainAllocation.Count} samples), of which publish p99 " +
            $"{_publishAllocation.Percentile(0.99):F0} B, max {_publishAllocation.Max:F0} B " +
            $"({_publishAllocation.Count} calls)",
            $"  - layout p99 {_layoutAllocation.Percentile(0.99):F0} B, max {_layoutAllocation.Max:F0} B " +
            $"({_layoutAllocation.Count} passes)",
            $"  - frame p99 {_frameAllocation.Percentile(0.99):F0} B, max {_frameAllocation.Max:F0} B " +
            $"({_frameAllocation.Count} frames)",
            $"- **Dropped keystrokes**: {_keyboard?.Dropped ?? 0}",
            $"- **Menu masks / failures**: {_keyboard?.MenuMasks ?? 0} / {_keyboard?.MenuMaskFailures ?? 0}",

            // A process-level fact, so it belongs here rather than beside the animation
            // figures - where it was first put, and where nobody saw it, because that
            // whole section is skipped until something has moved. On a hybrid CPU the
            // alternative to opting out is efficiency cores and a capped clock, which
            // no measurement of the work itself can see: it shows up only as waking
            // late, which is what the overshoot figures above measure.
            $"- **Power throttling opted out**: {PowerThrottling.IsOptedOut}" +
            $"{(PowerThrottling.OptOutFailure is { } why ? $" ({why})" : "")}",

            // The setting that decides whether holding a fine timer means anything at
            // all. Since Windows 11 a process with no visible window gets no
            // resolution guarantee unless it asks for one explicitly, and nothing
            // else reveals whether it did: `timeBeginPeriod` reports success either
            // way. False here means the frame interval below is capped near 46 Hz no
            // matter what the animation section claims to be asking for.
            $"- **Honors timer resolution**: {PowerThrottling.HonorsTimerResolution}" +
            $"{(PowerThrottling.TimerResolutionFailure is { } timerWhy ? $" ({timerWhy})" : "")}",

            // Should be zero forever. Non-zero means the hook callback threw and the
            // keystroke was passed through to the application instead of being acted
            // on - a binding that silently stopped working, which from the outside is
            // indistinguishable from having configured it wrong. The callback cannot
            // log the fault itself without allocating on the thread every keystroke on
            // the machine passes through, so it counts and this reports.
            $"- **Hook faults**: {_keyboard?.Faults ?? 0}",
            $"- **Dropped log entries**: {Log.Dropped}",
            $"- **GC**: gen0 {GC.CollectionCount(0)}, gen1 {GC.CollectionCount(1)}, gen2 {GC.CollectionCount(2)}",
            $"- **Allocated**: {GC.GetTotalAllocatedBytes(precise: false) / (1024 * 1024)} MB",
        }));

        report.AddSection("Animation", DescribeAnimation());

        report.AddSection("Contexts", DescribeContexts());

        report.AddCodeSection("Window tree", TreeRenderer.Render(_wm.Root, _wm.FocusedWindow));

        if (_configPath is not null && File.Exists(_configPath))
        {
            try
            {
                report.AddCodeSection($"Config ({_configPath})", File.ReadAllText(_configPath), "kdl");
            }
            catch (IOException ex)
            {
                report.AddSection("Config", $"(could not be read: {ex.Message})");
            }
        }

        return report.AddRecentLog().AddFooter().ToString();
    }

    /// <summary>
    /// What the animation path actually delivered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separate from the Performance section because the tick interval cannot answer
    /// any of it. The loop has two modes - 250 ms idle and 7 ms animating - so every
    /// percentile over the combined figure describes the ratio between them rather
    /// than either one. There was no configuration in which that line answered "did
    /// the last animation deliver its frames".
    /// </para>
    /// <para>
    /// Frames due is derived from the interval the loop asks for, not from the
    /// display. Until the interval comes from a refresh rate, "delivered against due"
    /// says whether the loop met its own target and nothing about whether that target
    /// matches the panel - which is why the line below says the interval is fixed.
    /// </para>
    /// </remarks>
    private string DescribeAnimation()
    {
        // Split into what the daemon is set up to do and what it has been observed
        // doing, because only the second half needs samples. Reporting them together
        // meant an idle desktop answered "nothing has been animated yet" to questions
        // like which frame rate is in force and whether the system has animation
        // switched off - which are exactly the questions somebody asks before anything
        // has moved. Twice now a line has been added here and been invisible for it.
        var lines = new List<string>
        {
            $"- **Enabled**: {_config.Animation.Enabled}" +
            $"{(_config.Animation.AnimateNewWindows ? ", including new windows" : "")}",

            // What the system says, separately from what the configuration says,
            // because either one saying no is a no and a single combined "False" would
            // send someone to edit a file that was never the reason.
            $"- **System allows animation**: {_systemWantsAnimation}" +
            $"{(_isRemoteSession ? " (but this is a remote session, so motion is off)" : "")}",

            $"- **Asking for**: {FrameInterval.TotalMilliseconds:F2} ms " +
            $"(~{(FrameInterval.TotalMilliseconds > 0 ? 1000.0 / FrameInterval.TotalMilliseconds : 0):F0} Hz), " +
            $"{(_config.Animation.FramesPerSecond is { } fixedFps
                ? $"from `animation {{ fps {fixedFps} }}`"
                : $"from the fastest display attached ({_displayHz} Hz)")}",

            // Reports what `timeBeginPeriod` returned, not what Windows honoured.
            // Those came apart once already and cost a long time to find: the call
            // succeeds for a windowless process, so this reads True while waits
            // overshoot by thirteen milliseconds. `Honors timer resolution` above is
            // what makes it meaningful, and the p10 overshoot below is what proves
            // it. Do not read this line on its own.
            $"- **Fine timer held while animating**: {_fineTimerHeldWhileAnimating}",
            $"- **High-resolution frame timer**: {_loop.HasHighResolutionFrameTimer}",
        };

        if (_frameInterval.Count == 0)
        {
            lines.Add("- Nothing has been animated yet, so there is nothing measured to report.");
            return string.Join('\n', lines);
        }

        double p50 = _frameInterval.Percentile(0.5);

        lines.AddRange(
        [

            $"- **Frame interval** (last {_frameInterval.Count}, animating only): " +
            $"p50 {p50:F2} ms, p99 {_frameInterval.Percentile(0.99):F2} ms, " +
            $"max {_frameInterval.Max:F2} ms all-time " +
            $"(~{(p50 > 0 ? 1000.0 / p50 : 0):F0} Hz)",

            $"- **Motions**: {_animationsStarted}",

            // p10 is here to separate two faults that p50 reports identically. If the
            // best tenth of waits land inside a millisecond, the timer granularity is
            // fine and anything worse is the scheduler being busy - a load problem.
            // If even the best waits overshoot by ten or more, the granularity itself
            // is coarse, every frame is late by construction, and no amount of idle
            // CPU will help. Only the second one is worth changing code over.
            $"- **Wake overshoot while pacing** (last {_loop.WakeOvershootPacing.Count}, " +
            $"timed-out waits only): p10 {_loop.WakeOvershootPacing.Percentile(0.1):F2} ms, " +
            $"p50 {_loop.WakeOvershootPacing.Percentile(0.5):F2} ms, " +
            $"p99 {_loop.WakeOvershootPacing.Percentile(0.99):F2} ms, " +
            $"max {_loop.WakeOvershootPacing.Max:F2} ms all-time",

            $"- **Commit frame** (last {_commitFrameDuration.Count}): " +
            $"p50 {_commitFrameDuration.Percentile(0.5):F2} ms, " +
            $"p99 {_commitFrameDuration.Percentile(0.99):F2} ms, " +
            $"max {_commitFrameDuration.Max:F2} ms all-time",

            $"- **Windows per frame** (last {_frameBatchSize.Count}): " +
            $"p50 {_frameBatchSize.Percentile(0.5):F0}, " +
            $"p99 {_frameBatchSize.Percentile(0.99):F0}, " +
            $"max {_frameBatchSize.Max:F0} all-time",

            // Frames not posted because the window had not applied the previous one.
            // High against the frames delivered means the applications, not the loop,
            // are the limit on how smooth motion can be on this machine - and that a
            // lower `fps` would cost nothing visible.
            $"- **Frames withheld** (window still applying the frame before): {_committer.FramesWithheld} all-time",
        ]);

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Picks the workspace a newly-managed window is placed on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Follows focus by default: the workspace being looked at is what someone who has
    /// just pressed a launcher key means, and it is what every comparable window
    /// manager does.
    /// </para>
    /// <para>
    /// It previously always used the active workspace of whichever monitor the window
    /// opened on, reasoning that an application launched onto a secondary display
    /// should stay there rather than teleporting to wherever focus happened to be.
    /// That is right for an application that chooses its display deliberately, and
    /// wrong for the far more common case: Windows reopens most applications wherever
    /// they were last, which has nothing to do with where the user is now. The
    /// reported symptom was launching something while working on one monitor and
    /// finding it had opened on the other.
    /// </para>
    /// <para>
    /// The old behaviour is still available, because the reasoning behind it was not
    /// wrong - only wrong as a default.
    /// </para>
    /// </remarks>
    private WorkspaceNode? WorkspaceFor(nint handle) =>
        _config.NewWindowPlacement == NewWindowPlacement.FollowWindow
            ? WorkspaceOfMonitorContaining(handle)
            : _wm.FocusedWorkspace ?? WorkspaceOfMonitorContaining(handle);

    /// <summary>The active workspace of whichever monitor the window opened on.</summary>
    private WorkspaceNode? WorkspaceOfMonitorContaining(nint handle)
    {
        MonitorInfo? info = MonitorSource.ForWindow(handle);
        if (info is null) return null;

        MonitorNode? monitor = _wm.Root.FindMonitor(info.Value.DeviceId);
        return monitor?.ActiveWorkspace;
    }

    /// <summary>
    /// The workspace a window should be restored to from the saved session.
    /// </summary>
    /// <remarks>
    /// Only consulted while adopting the windows that existed at startup. Applying
    /// it later would mean a window opened an hour into a session could be yanked
    /// onto a workspace the user was not looking at.
    /// </remarks>
    private WorkspaceNode? RestoredWorkspaceFor(WindowNode window, bool requireHandleMatch)
    {
        if (_session is null) return null;

        RememberedWindow? remembered = SessionStore.Match(
            _session, window.Identity, window.Handle, _claimedSessionEntries, requireHandleMatch);
        if (remembered is null) return null;

        WorkspaceNode? workspace = _wm.Root.FindWorkspace(remembered.Workspace);
        if (workspace is null) return null;

        foreach (string tag in remembered.Tags) window.AddTagForRestore(tag);
        window.IsSticky = remembered.Sticky;

        if (Enum.TryParse(remembered.State, out WindowState state) && state != WindowState.Minimised)
        {
            // A native minimisation is current intent, not a stale placement hint.
            // Overwriting it with saved Tiling left an empty tile until the user
            // restored the window. Keep the saved base state for that eventual return.
            if (window.State != WindowState.Minimised) window.State = state;
            else if (state is WindowState.Tiling or WindowState.Floating) window.StateBeforeAway = state;
        }

        Log.Debug(LogCategory.Window,
            $"restored \"{window.Identity.Title.Truncate(32)}\" to workspace {workspace.Name}");

        return workspace;
    }

    /// <summary>Brings windows that already exist under management at startup.</summary>
    private void AdoptExistingWindows()
    {
        _session = SessionStore.Load(_sessionPath);

        if (_session is not null)
        {
            Log.Info(LogCategory.Wm,
                $"session loaded: {_session.Windows.Count} remembered windows from {_session.SavedAt:g}");
        }

        _restoring = true;
        _revived = 0;
        _revivalBudget = _session?.Windows.Count ?? 0;

        try
        {
            // Match identities before guesses, irrespective of EnumWindows order.
            // A new visible browser window must not consume the placement belonging
            // to a surviving concealed one that happens to be enumerated later.
            if (_session is not null)
            {
                foreach (RememberedWindow remembered in _session.Windows)
                {
                    if (remembered.Handle != 0)
                        TryManage((nint)remembered.Handle, exactSessionMatch: true);
                }
            }

            foreach (nint handle in Win32Window.EnumerateTopLevel()) TryManage(handle);
        }
        finally
        {
            // Always reported, so a recovery that runs away is visible in the log
            // without anyone having to think to look for it.
            if (_revived > 0 || _revivalBudget > 0)
            {
                Log.Info(LogCategory.Wm,
                    $"startup recovery: revived {_revived} of {_revivalBudget} remembered window(s)");
            }

            RestoreTheView();

            // Restoration applies only to the initial adoption pass. A window opened
            // later must land where the user is, not where an old session says.
            _restoring = false;
            _session = null;
            _claimedSessionEntries.Clear();
        }
    }

    /// <summary>
    /// Puts each monitor back on the workspace it was showing, and focus back on the
    /// monitor that had it.
    /// </summary>
    /// <remarks>
    /// Restoring the windows and not the view is only half the job: a restart landed
    /// the user on whichever workspace happened to sort first, with the one they had
    /// been working on still there but somewhere else, and every window in the right
    /// place except the one in front of them.
    /// </remarks>
    private void RestoreTheView()
    {
        if (_session?.Monitors is not { Count: > 0 } monitors) return;

        MonitorNode? focused = null;

        foreach (RememberedMonitor remembered in monitors)
        {
            // By connector path where both sides know it, by GDI name otherwise. A
            // replug can hand the same panel a different name, and the view saved on
            // \\.\DISPLAY2 belongs to the panel, not to the name.
            MonitorNode? monitor = SessionStore.FindRemembered(_wm.Root, remembered);

            // A monitor that is no longer attached takes its view with it. The
            // workspaces themselves have already been re-homed by the config.
            if (monitor is null) continue;

            if (monitor.FindWorkspace(remembered.ActiveWorkspace) is { } workspace)
                Publish(_wm.ActivateWorkspace(workspace));

            if (remembered.Focused) focused = monitor;
        }

        // Focus last, so activating the other monitors cannot steal it back.
        if (focused?.ActiveWorkspace is { } target)
        {
            Publish(_wm.ActivateWorkspace(target));

            Log.Info(LogCategory.Wm,
                $"restored the view: {target.Name} on {focused.DeviceId}");
        }

        KeepTheWindowInFrontInView();
    }

    /// <summary>
    /// Overrides the restored view when it would hide the window the user is looking at.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The session is a memory of where things were last time; the foreground window
    /// is where the user is now. When they disagree, now wins.
    /// </para>
    /// <para>
    /// This is not hypothetical - it is how Shubbak is almost always started. You
    /// launch it from a terminal, and the session remembers some other workspace as
    /// the one that was showing, so the first thing the window manager does is switch
    /// away from the window you just typed into. From the outside that reads as having
    /// lost the terminal, or as the thing having crashed and taken the desktop with it.
    /// </para>
    /// <para>
    /// Nothing has been moved at this point, so the foreground window really is what is
    /// on screen rather than something Shubbak has just put there.
    /// </para>
    /// </remarks>
    private void KeepTheWindowInFrontInView()
    {
        nint foreground = Win32Window.GetForeground();

        _ = _windows.TryGet(foreground, out WindowNode? inFront);

        if (WorkspaceToKeepInView(inFront) is not { } itsWorkspace) return;

        Publish(_wm.ActivateWorkspace(itsWorkspace));

        Log.Info(LogCategory.Wm,
            $"showing {itsWorkspace.Name} instead: it has the window in front " +
            $"(\"{inFront!.Identity.Title.Truncate(40)}\")");
    }

    /// <summary>
    /// The workspace that must be shown so the window in front stays visible, or null
    /// when the restored view already shows it.
    /// </summary>
    /// <remarks>
    /// Separated from reading the desktop so the decision can be tested. Getting it
    /// wrong is not subtle - it either switches away from the window the user is
    /// looking at, or overrides a perfectly good restored view for no reason.
    /// </remarks>
    internal static WorkspaceNode? WorkspaceToKeepInView(WindowNode? inFront)
    {
        // Nothing in front, or nothing Shubbak manages. A window it does not manage
        // is not on a workspace at all, so there is no view that would show it.
        if (inFront?.Workspace is not { } workspace) return null;

        // A workspace no monitor is hosting cannot be displayed, so activating it
        // would show the user nothing at all. Declared in the config but not yet
        // taken by a monitor is the ordinary way to be in this state.
        if (workspace.Monitor is null) return null;

        // The session and the desktop agree. Activating it again would be a no-op the
        // state machine short-circuits anyway, but saying so here is clearer than
        // relying on that.
        return inFront.IsOnADisplayedWorkspace ? null : workspace;
    }

    // ---- rules -------------------------------------------------------------

    internal static WindowAttributes ToAttributes(nint handle)
    {
        uint processId = Win32Window.GetProcessId(handle);
        string? path = Win32Window.GetProcessPath(processId);

        return new WindowAttributes(
            Win32Window.GetTitle(handle),
            Win32Window.GetClassName(handle),
            path is null ? string.Empty : Path.GetFileNameWithoutExtension(path),
            path);
    }

    private void ApplyRules(WindowNode window, WindowAttributes attributes, RuleTrigger trigger)
    {
        IReadOnlyList<WindowRule> rules = _rules.For(trigger);

        // Indexed rather than foreach: this runs on the tick path for every title
        // change once any rule wants them, and the enumerator for an IReadOnlyList is
        // an interface call per element that allocates.
        for (int i = 0; i < rules.Count; i++)
        {
            WindowRule rule = rules[i];

            if (!_rules.Matches(rule, attributes)) continue;

            // Rules act on the window they matched, so focus is moved there first.
            // Otherwise `move --workspace 5` in a rule would move whatever the user
            // happened to be looking at.
            //
            // And the target is declared settled, so ResolveTarget does not consult the
            // desktop's foreground. That check exists to stop a keybinding acting on a
            // window Shubbak does not manage while the user is looking at one; a rule's
            // window is not the one the user is looking at - it has just appeared, often
            // behind whatever is in front - and when what was in front was unmanaged, the
            // rule's tile, float or move was refused with a complaint about that other
            // window. Masked whenever the user's focus was on a managed window, which is
            // most of the time; found by the end-to-end test, whose test window opened
            // over an unmanaged browser.
            WindowNode? previous = _wm.FocusedWindow;

            Publish(_wm.FocusWindow(window));

            foreach (WmCommand command in rule.Commands)
            {
                if (command is IgnoreCommand or ManageCommand or NoFocusCommand) continue;

                _ = RunCommand(command, origin: null, targetSettled: true);
            }

            if (previous is not null && !ReferenceEquals(previous, window) && previous.Workspace is not null)
                Publish(_wm.FocusWindow(previous));
        }
    }

    // ---- commands ----------------------------------------------------------

    /// <summary>Runs a sequence of commands, as a keybinding or a rule does.</summary>
    /// <remarks>
    /// <para>
    /// Every command runs, whatever the one before it returned. The pipe stops at the
    /// first failure and this does not; see <c>WmDaemonIpc.RunCommandAsync</c> for why
    /// the two differ and why nothing should depend on either.
    /// </para>
    /// <para>
    /// The outcome is dropped rather than ignored. A command that resolves to nothing
    /// has already published its own rejection, carrying a far better explanation than
    /// anything reconstructed here, and that is what reaches the log and the IPC
    /// subscribers. Only a caller that owes someone an answer - the pipe - needs the
    /// outcome handed back, and it calls <see cref="RunCommand"/> for itself.
    /// </para>
    /// </remarks>
    private void Execute(IEnumerable<WmCommand> commands, long gesture = 0)
    {
        foreach (WmCommand command in commands) _ = RunCommand(command, rememberLayout: gesture != 0, gesture: gesture);
    }

    /// <summary>
    /// Points the window manager at whichever window is actually in front, before a
    /// command that acts on one is run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Focus is not Shubbak's to define. The window in front may be a dialog, a tray
    /// popup, or an application the filter passed over - and for those, nothing
    /// updates the focused window, so it still names whatever was focused before.
    /// Every command that acts on "the focused window" then acted on that earlier one:
    /// the float key untiled a window elsewhere on screen, and the close key would
    /// have closed it, with nothing said either way.
    /// </para>
    /// <para>
    /// Commands that act on a workspace, a monitor, or focus itself are left alone.
    /// They stay useful from an unmanaged window - moving focus out of one is exactly
    /// how it is left - and refusing them would break clicking a workspace on the bar,
    /// whose own window is not managed either.
    /// </para>
    /// </remarks>
    /// <returns>Whether the command should run.</returns>
    private bool ResolveTarget(WmCommand command)
    {
        if (!command.TargetsFocusedWindow) return true;

        nint foreground = Win32Window.GetForeground();
        if (foreground == 0) return true;

        // The focus sink in front means nothing is: it holds the keyboard because the
        // workspace has nothing to hold it, or because its only window is minimised. The
        // tree already says which - no focused window, or that minimised one - and the
        // command is answered from there: toggle-minimized brings the window it put
        // away back, which is the promise the key makes, and the rest are refused as
        // having no window, which is the truth. Refusing here instead named the sink
        // as an unmanaged window the user should adopt, which is absurd advice about
        // a window they cannot see.
        //
        // The desktop is deliberately not given the same pass. A person can be
        // working on it - its icons - and the close key must not reach a window they
        // are not looking at.
        if (_sink.Is(foreground)) return true;

        // Managed, so Shubbak's own idea of focus is the authority - even when the two
        // disagree. They disagree constantly for a moment at a time: SetForegroundWindow
        // is asynchronous, so immediately after a focus command the desktop still names
        // the previous window.
        //
        // Re-syncing to the desktop here looked harmless and was not. Pressing a focus
        // key and then a move key quickly enough moved the window focus had just left,
        // because the desktop had not caught up yet - and pressing the same key again
        // worked, which is what made it look like a swap rather than a race.
        //
        // A genuine click raises a foreground event, which updates focus properly. This
        // check exists only to notice a window Shubbak does not manage at all.
        if (_windows.IsManaged(foreground)) return true;

        // Toggle-managed is exempt: acting on a window Shubbak does not manage is the
        // entire purpose of it, and it reads the foreground window itself.
        if (command is ToggleManagedCommand) return true;

        // A scratchpad command whose slot is already occupied is a summon, not a
        // stash, and a summon needs somewhere to put a window rather than a window to
        // send away.
        //
        // Without this the scratchpad was one-way. Stashing the last window on a
        // workspace leaves nothing focused, so the foreground becomes the desktop or
        // some shell window Shubbak does not manage - and the very next press of the
        // same key was refused here, before ToggleScratchpad could run. The window was
        // not lost, and nothing said anything: it read as "it vanishes, and pressing
        // it again does nothing".
        if (command is ScratchpadCommand scratchpad && _wm.IsScratchpadOccupied(scratchpad.Slot))
            return true;

        // Evaluated once. It is about ten Win32 calls including an OpenProcess, and it
        // was being run twice on the same handle for every refused command - once to
        // decide, and again to explain.
        ManageDecision decision = WindowFilter.Evaluate(foreground);

        // The focused window is one of ours and merely sits behind something that is
        // not - a dialog that has just opened, a flyout. The command was meant for it.
        if (_wm.FocusedWindow is { } focused &&
            Win32Window.Exists((nint)focused.Handle) &&
            decision.Reason is ExclusionReason.ToolWindow)
        {
            return true;
        }

        if (_config.UnmanagedWindowCommands == UnmanagedWindowCommands.Adopt)
        {
            _ = SetManaged(new SetManagedCommand(WindowManagementMode.Managed, foreground));

            if (_windows.TryGet(foreground, out WindowNode? adopted))
            {
                Publish(_wm.FocusWindow(adopted));
                return true;
            }
        }

        Publish(new WmResult(false, [new CommandRejected(command.Name, DescribeForeground(foreground, decision))]));
        return false;
    }

    /// <summary>Explains which window is in front and why it was not acted on.</summary>
    /// <remarks>
    /// Names the window rather than saying "no focused window". The whole difficulty
    /// is that the user is looking straight at it, so a message that does not identify
    /// it reads as the keybinding being broken.
    /// </remarks>
    private static string DescribeForeground(nint foreground, ManageDecision decision)
    {
        string title = Win32Window.GetTitle(foreground).Truncate(40);
        string className = Win32Window.GetClassName(foreground);

        return
            $"\"{title}\" [{className}] is not managed ({decision.Explain()}). " +
            "Take it on with toggle-managed, add a rule, or set " +
            "unmanaged-window-commands \"adopt\".";
    }

    /// <summary>
    /// Records which binding mode is active, and how to leave one that swallows keys.
    /// </summary>
    /// <remarks>
    /// At info rather than debug. A mode that makes the keyboard inert is the one
    /// state where the log is the only thing that can still be read, and "which keys
    /// still work" is the only question worth answering at that point.
    /// </remarks>
    private void ReportBindingMode(string? mode)
    {
        if (mode is null)
        {
            Log.Info(LogCategory.Hook, "binding mode cleared; the default bindings are back");
            return;
        }

        BindingMode? declared = _config.BindingModes
            .FirstOrDefault(m => string.Equals(m.Name, mode, StringComparison.OrdinalIgnoreCase));

        if (declared is null || declared.PassThrough)
        {
            Log.Info(LogCategory.Hook, $"binding mode '{mode}' active");
            return;
        }

        string[] exits = [.. declared.Keybindings
            .Where(b => b.Commands.Any(c => c is DisableBindingModeCommand or EnableBindingModeCommand))
            .Select(b => b.Key.Display)];

        Log.Info(LogCategory.Hook,
            $"binding mode '{mode}' active and swallowing every key. " +
            $"Way out: {(exits.Length > 0 ? string.Join(" or ", exits) : "none bound")}, " +
            "or run: shubbak wm-disable-binding-mode");
    }

    /// <summary>Whether the pipe may be used to launch processes.</summary>
    internal bool AllowShellExecOverIpc => _config.AllowShellExecOverIpc;

    /// <summary>
    /// Every keybinding the loaded configuration declares, default and modal alike.
    /// </summary>
    /// <remarks>
    /// Answers "what did I actually bind?", which is otherwise only answerable by
    /// reading the config file and mentally applying every <c>for-each</c> expansion -
    /// and the expansions are exactly where a binding goes missing.
    /// </remarks>
    internal IReadOnlyList<BindingInfo> DescribeBindings()
    {
        if (_bindingDescriptions is not null) return _bindingDescriptions;
        List<BindingInfo> bindings = [];

        foreach (Keybinding binding in _config.Keybindings)
            bindings.Add(Describe(binding, mode: null));

        foreach (Config.BindingMode mode in _config.BindingModes)
            foreach (Keybinding binding in mode.Keybindings)
                bindings.Add(Describe(binding, mode.Name));

        return _bindingDescriptions = bindings;
    }

    // Keep v2's ordinary bindings list intact: an older client would mistake a context-only
    // declaration for a default binding. Only a palette that understands the extra field reads it.
    internal IReadOnlyList<BindingInfo>? DescribeContextBindings()
    {
        if (_contextBindingDescriptions is null)
        {
            List<BindingInfo> bindings = [];
            foreach (ContextDefinition context in _baseConfig.Contexts)
                foreach (Keybinding binding in context.Effects.Bindings)
                    bindings.Add(Describe(binding, null, context.Name));
            _contextBindingDescriptions = bindings;
        }
        return _contextBindingDescriptions.Count == 0 ? null : _contextBindingDescriptions;
    }

    private static BindingInfo Describe(Keybinding binding, string? mode, string? context = null) => new(
        binding.Key.Display, mode, [.. binding.Commands.Select(c => c.Name)], binding.RepeatsOnHold) { Context = context };

    private IReadOnlyList<BindingInfo>? _bindingDescriptions;
    private List<BindingInfo>? _contextBindingDescriptions;

    internal InspectionReport ExplainKey(KeyBinding key) =>
        _bindings.Explain(key, _contexts.ActiveDefinitions(), _suspended, _resumeHotKey.Display);

    /// <summary>
    /// The workspaces a window will follow you to, other than the one it is on.
    /// </summary>
    /// <remarks>
    /// The tag set records complete membership, so it includes the workspace the
    /// window currently occupies - see <see cref="Core.Wm.WindowManager.Tag"/>, which
    /// explains why that is necessary for it to be able to come back. Reporting it
    /// verbatim would list where the window already is alongside where it will go,
    /// which is the noisier half of the answer.
    /// </remarks>
    internal static IReadOnlyList<string> TagsElsewhere(WindowNode window)
    {
        string? here = window.Workspace?.Name;

        return [.. window.Tags.Where(t => !string.Equals(t, here, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>Explains that a window has become a member of other workspaces.</summary>
    /// <remarks>
    /// <para>
    /// At info, and for the same reason the binding mode is: this is a state that
    /// silently changes how a window behaves for the rest of its life, and nothing
    /// else anywhere reports it. A window that relocates itself whenever you switch
    /// workspace reads as a window manager bug, and the only thing that can say
    /// otherwise is this line.
    /// </para>
    /// <para>
    /// Names the user's own key rather than the command, looked up the same way
    /// <see cref="ReportBindingMode"/> finds the way out of a swallowing mode. Being
    /// told to run <c>tag --clear</c> is less use than being told to press the key
    /// already sitting in the config.
    /// </para>
    /// </remarks>
    private void ReportTags(WindowTagsChanged changed)
    {
        WindowNode window = changed.Window;
        string title = window.Identity.Title.Truncate(40);

        if (!window.HasTags)
        {
            Log.Info(LogCategory.Window, $"cleared the tags on 0x{window.Handle:X} \"{title}\"");
            return;
        }

        if (window.IsSticky)
        {
            Log.Info(LogCategory.Window,
                $"0x{window.Handle:X} \"{title}\" is sticky; it follows every workspace on its monitor. " +
                $"{HowToClear()}");

            return;
        }

        string? here = window.Workspace?.Name;

        string[] elsewhere =
        [
            .. window.Tags.Where(t => !string.Equals(t, here, StringComparison.OrdinalIgnoreCase)),
        ];

        if (elsewhere.Length == 0) return;

        Log.Info(LogCategory.Window,
            $"tagged 0x{window.Handle:X} \"{title}\" - it is now also on " +
            $"{string.Join(", ", elsewhere.Select(t => $"\"{t}\""))} and will follow you there. " +
            $"{HowToClear()}");
    }

    /// <summary>The key bound to clearing tags, or the command when none is.</summary>
    private string HowToClear()
    {
        string[] keys =
        [
            .. _config.Keybindings
                .Where(b => b.Commands.Any(c => c is ClearTagsCommand))
                .Select(b => b.Key.Display),
        ];

        return keys.Length > 0
            ? $"Clear it with {string.Join(" or ", keys)}."
            : "Clear it by binding tag --clear, or run: shubbak tag --clear";
    }

    /// <param name="command">What to run.</param>
    /// <param name="origin">The pipe client asking, when one is, so a pin can be attributed to it.</param>
    /// <param name="targetSettled">
    /// Whether the caller has already put focus on the window the command is for, so
    /// the desktop's foreground is not consulted. True for a rule, which acts on the
    /// window it matched; false for a keybinding or the pipe, which act on whatever
    /// the user is looking at and must be refused when that is not one of ours.
    /// </param>
    /// <param name="rememberLayout">Whether this is an explicit user edit.</param>
    /// <param name="gesture">Nonzero across the commands and repeats of one physical press.</param>
    internal CommandOutcome RunCommand(WmCommand command, CommandOrigin? origin = null, bool targetSettled = false,
        bool rememberLayout = true, long gesture = 0)
    {
        if (!targetSettled && !ResolveTarget(command))
        {
            return new CommandOutcome(
                new WmResult(false, [new CommandRejected(command.Name, "the focused window is not managed")]));
        }

        CommandOrigin? previous = _commandOrigin;
        _commandOrigin = origin;

        try
        {
            CommandOutcome outcome = _executor.Execute(command, rememberLayout && !targetSettled, gesture);

            // The one host action whose answer the caller needs. Suspend, exit and the
            // rest cannot fail in a way a reply could say; a pin can - the context may
            // not exist - and the command line asking for it should hear so.
            if (outcome.Action == HostAction.Context && outcome.Payload is { } payload)
                outcome = PinContext(CommandExecutor.Decode(payload));

            // The other one. Whether the arrangement exists, whether anything in it is
            // here, how many were placed: all of it is the answer.
            if (outcome.Action == HostAction.Arrangement && outcome.Payload is { } arrangement)
                outcome = ArrangeWorkspace(CommandExecutor.DecodeArrangement(arrangement), rememberLayout && !targetSettled, gesture);

            if (outcome.Action == HostAction.SetManaged && outcome.Payload is { } management)
                outcome = SetManaged(CommandExecutor.DecodeManagement(management));

            if (outcome.Action == HostAction.ToggleManaged)
                outcome = ToggleManaged();

            Publish(outcome.Result);
            PerformHostAction(outcome);

            return outcome;
        }
        finally
        {
            _commandOrigin = previous;
        }
    }

    /// <summary>
    /// Explains how Shubbak sees a window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Reports every matchable attribute, whether the window is manageable and why
    /// not if it is not, and which configured rules match. This is the answer to
    /// "why is this window not being tiled?", which is otherwise diagnosed only by
    /// trial and error.
    /// </para>
    /// <para>
    /// Returns the facts rather than a rendering of them. Two clients ask for this -
    /// the command line, which prints it, and the palette, which shows it as rows -
    /// and while this built text the second had to take the first one's column
    /// padding apart again to find the labels. Whitespace is a poor interface and was
    /// never tested as one; the fields are the interface now, and the columns are
    /// decided in exactly one place, next to the code that prints them.
    /// </para>
    /// </remarks>
    internal WindowReport Inspect(nint handle)
    {
        WindowAttributes attributes = ToAttributes(handle);
        ManageDecision decision = WindowFilter.Evaluate(handle);
        Rect bounds = Win32Window.GetBounds(handle);

        _windows.TryGet(handle, out WindowNode? window);

        List<RuleReport> rules = new(_config.Rules.Count);

        foreach (WindowRule rule in _config.Rules)
        {
            rules.Add(new RuleReport(
                rule.Name,
                rule.Span.Start.Line,
                rule.Matches(attributes, _config.Apps),
                [.. rule.Commands.Select(c => c.Name)],
                TriggerName(rule.Trigger)));
        }

        List<AppReport> apps = new(_config.Apps.Count);

        foreach ((string name, AppDefinition app) in _config.Apps)
        {
            bool matched = app.Matches(attributes);

            // Only for the ones that missed. Listing the matchers of an app that
            // matched would be restating the definition back at the reader, and the
            // question this answers is always "why did this one not fire?".
            List<string> failed = [];

            if (!matched)
            {
                foreach (WindowMatcher matcher in app.Matchers)
                {
                    if (!matcher.Matches(attributes.Get(matcher.Target)))
                        failed.Add(matcher.ToString() ?? string.Empty);
                }
            }

            apps.Add(new AppReport(name, matched, failed));
        }

        return new WindowReport(
            handle,
            attributes.Title,
            attributes.ClassName,
            attributes.ProcessName,
            attributes.ProcessPath,
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            Win32Window.GetStyleBits(handle),
            Win32Window.GetExStyleBits(handle),
            Win32Window.IsVisible(handle),
            Win32Window.GetCloakState(handle).ToString(),
            Win32Window.IsMinimised(handle),
            decision.Manageable,
            decision.Explain(),
            decision.Summarise(),
            window is not null,
            window is null && _windows.ExclusionFor(handle)?.Rule is not null,
            window is null ? null : new ManagedWindowReport(
                window.Id.Value,
                window.State.ToString(),
                window.Workspace?.Name ?? "(none)",
                ReferenceEquals(window, _wm.FocusedWindow),
                window.IsSticky,

                // Membership, which this report was once silent about.
                //
                // A tagged window relocates to whichever of its workspaces was
                // activated last, so it appears to follow the user around - and
                // nothing anywhere said it was tagged. This report exists to answer
                // "why is this window behaving like this?", answered that well for
                // windows it does not manage, and then went quiet about the most
                // confusing state a managed one can be in. A stray keypress was
                // enough to reach it and there was no way to see it and no way to
                // find the way out.
                TagsElsewhere(window),
                window.ScratchpadName),
            rules,
            apps,

            // Whether a rule could change the verdict, when the verdict is no. This is
            // what lets a client offer "manage it" only where the offer is honest.
            decision.Manageable ? null : WindowFilter.CanBeOverridden(decision.Reason),
            _windows.DescribeManagement(handle, decision));
    }

    /// <summary>A trigger as the config spells it, for reports and the rule list.</summary>
    internal static string TriggerName(RuleTrigger trigger) => trigger switch
    {
        RuleTrigger.OnTitleChange => "title-change",
        RuleTrigger.OnFocus => "focus",
        _ => "manage",
    };

    /// <summary>
    /// Every rule in force, for <c>query rules</c>.
    /// </summary>
    /// <remarks>
    /// The effective set: the file's own rules and those of the contexts that hold
    /// right now, in the order they are consulted. A rule that belongs to a context
    /// says so, because removing it means finding it under that context in the file.
    /// </remarks>
    internal IReadOnlyList<RuleInfo> DescribeRules()
    {
        List<RuleInfo> rules = new(_config.Rules.Count);

        // A rule's span says where it is; which context it came from does not travel
        // with it, so the contexts are asked which of their rules are in force.
        Dictionary<TextSpan, string> owners = [];

        foreach (ContextDefinition context in _contexts.ActiveDefinitions())
            foreach (WindowRule rule in context.Effects.Rules)
                owners[rule.Span] = context.Name;

        foreach (WindowRule rule in _config.Rules)
        {
            rules.Add(new RuleInfo(
                rule.Name,
                rule.Span.Start.Line,
                TriggerName(rule.Trigger),
                [.. rule.Commands.Select(c => c.Name)],
                owners.GetValueOrDefault(rule.Span)));
        }

        return rules;
    }

    /// <summary>
    /// Takes the focused window under management, or releases it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Works on the foreground window when nothing is managed, which is the whole
    /// point: the window you want to take on is by definition not one Shubbak knows
    /// about, so there is no node to name it by.
    /// </para>
    /// <para>
    /// Releasing records the window as ignored. Without that it would be picked up
    /// again by the next event it happened to raise - and a window raises a great many
    /// - so letting go would last a fraction of a second.
    /// </para>
    /// </remarks>
    private CommandOutcome ToggleManaged()
    {
        // The window in front, not the one the tree thinks is focused. Written the
        // other way round it was useless for the one job it has: focus sitting on an
        // unmanaged window leaves the tree naming whatever was focused before, so
        // asking to take on the window in front released a different one instead.
        nint handle = Win32Window.GetForeground();

        if (handle == 0 && _wm.FocusedWindow is { } focused) handle = (nint)focused.Handle;

        return SetManaged(new SetManagedCommand(
            _windows.IsManaged(handle) ? WindowManagementMode.Unmanaged : WindowManagementMode.Managed,
            handle), "toggle-managed");
    }

    /// <summary>A per-window override, applied to the handle the caller actually selected.</summary>
    private CommandOutcome SetManaged(SetManagedCommand command, string verb = "set-managed")
    {
        nint handle = command.Handle is { } target ? (nint)target : Win32Window.GetForeground();
        if (handle == 0 && command.Handle is null && _wm.FocusedWindow is { } focused)
            handle = (nint)focused.Handle;

        if (_management.Set(handle, command.Mode) is { } refusal)
            return new(new WmResult(false, [new CommandRejected(verb, $"Window 0x{handle:X}: {refusal}")]));

        Log.Info(LogCategory.Window,
            $"management of 0x{handle:X} \"{Win32Window.GetTitle(handle).Truncate(40)}\" set to {command.Mode.ToString().ToLowerInvariant()}");
        return new(new WmResult(true, []));
    }

    /// <summary>Re-evaluates this window without disrupting an existing placement that remains eligible.</summary>
    private void RestoreDefaultManagement(nint handle)
    {
        if (!_windows.IsManaged(handle))
        {
            TryManage(handle);
            return;
        }

        WindowAttributes attributes = ToAttributes(handle);
        if (_rules.IgnoringRule(attributes) is { } ignoring)
        {
            TryUnmanage(handle, WindowExclusion.ByRule(ignoring));
            return;
        }

        // Our own cloak is not a reason to release a window on another workspace.
        ManageDecision decision = WindowFilter.Evaluate(handle, concealedAreEligible: _committer.IsConcealing(handle));
        if (!decision.Manageable &&
            !(WindowFilter.CanBeOverridden(decision.Reason) && _rules.ShouldForceManage(attributes)))
        {
            TryUnmanage(handle);
        }
    }

    private void PerformHostAction(CommandOutcome outcome)
    {
        switch (outcome.Action)
        {
            case HostAction.CloseFocusedWindow:
                if (_wm.FocusedWindow is { } window)
                {
                    // Said at info, always. Closing is the one thing this program does
                    // to a window that cannot be undone, and a window that vanished
                    // during a session of tests could not be traced to anything: the
                    // key that closed it was logged only at debug, and the log had
                    // rotated. One line per close is cheap, and it is the line that
                    // answers "what happened to my Notepad".
                    Log.Info(LogCategory.Command,
                        $"closing 0x{window.Handle:X} \"{window.Identity.Title.Truncate(40)}\" ({window.Identity.ProcessName}) on request");

                    WindowActions.Close((nint)window.Handle);
                }

                break;

            case HostAction.ShellExecute:
                if (outcome.Payload is { } commandLine) ShellExecute(commandLine);
                break;

            case HostAction.ReloadConfig:
                bool accepted = LoadConfig(_configPath, initial: false);
                _layoutDirty = true;

                // Announced so the bar, which is a separate process reading the same
                // file, reloads at the same moment rather than keeping whatever it was
                // launched with.
                //
                // Through Publish, because that is the only path that reaches the IPC
                // subscribers. An earlier version raised a daemon-level event instead,
                // which announced it to nothing at all - that event never had a single
                // subscriber. The bar carried on with its old configuration and said
                // nothing, which looked exactly like a reload that had worked.
                Publish(new WmResult(true, [new ConfigReloaded(_configPath, accepted)]));
                break;

            case HostAction.Redraw:
                // Forget every cached rectangle so the next pass re-applies all of
                // them, even the ones already thought to be correct.
                foreach (nint handle in _windows.Handles) _committer.Forget(handle);
                _layoutDirty = true;
                break;

            case HostAction.Exit:
                Log.Info(LogCategory.Wm, "exit requested");
                Stop();
                break;

            case HostAction.ExitAll:
                // The flag is all that differs from Exit. The notice that carries it is
                // written by LeaveCleanly, after the loop has stopped, which is the same
                // moment and the same code path as any other exit.
                Log.Info(LogCategory.Wm, "exit requested for everything: the bar, the palette and the watcher are asked to leave too");
                _exitingEverything = true;
                Stop();
                break;

            case HostAction.Suspend:
                Suspend();
                break;

            case HostAction.Resume:
                Resume();
                break;

            case HostAction.ToggleSuspend:
                if (_suspended) Resume();
                else Suspend();
                break;

            case HostAction.RevealWindow:
                if (outcome.Payload is { } target) RevealWindow(target);
                break;

            case HostAction.Signal:
                if (outcome.Payload is { } signal) RaiseSignal(signal);
                break;

            case HostAction.Context:
            case HostAction.Arrangement:
            case HostAction.ToggleManaged:
            case HostAction.SetManaged:
                // Already handled in RunCommand, which needed the answer.
                break;

            case HostAction.None:
            default:
                break;
        }
    }

    // ---- contexts ------------------------------------------------------------

    /// <summary>The contexts that hold right now, in declaration order, for the snapshot.</summary>
    internal IReadOnlyList<string> ActiveContexts => _contexts.ActiveNames();

    /// <summary>Everything about every context, for <c>query contexts</c>.</summary>
    internal IReadOnlyList<ContextReport> ReportContexts() =>
        _contexts.Report(ContextFactsNow(), Stopwatch.GetTimestamp());

    private ContextFacts ContextFactsNow() =>
        new(_wm.Root, _wm.FocusedWorkspace, _windows, _displayTopology, _isRemoteSession, _userActivity);

    /// <summary>
    /// Pins a context or takes its pin off, and applies the consequence at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Evaluated here rather than left to the next tick, so the command's reply follows
    /// the change: <c>shubbak context --set presenting</c> returns after the gaps have
    /// closed and the event has gone out, which is what a script chaining commands
    /// needs and what a person watching the screen expects.
    /// </para>
    /// <para>
    /// Not while suspended. A suspended window manager arranges nothing, and applying a
    /// context is arranging; the pin is kept and takes effect on resume, and the log
    /// says so.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Saves, restores or deletes a named arrangement of the focused workspace.
    /// </summary>
    /// <remarks>
    /// The file is the host's; the tree is the state machine's. A save reads the tree
    /// and writes the file; a restore reads the file and hands the tree to
    /// <see cref="WindowManager.RestoreArrangement"/>, whose events say how it went.
    /// </remarks>
    private CommandOutcome ArrangeWorkspace(ArrangementCommand command, bool rememberLayout, long gesture)
    {
        switch (command.Action)
        {
            case ArrangementAction.Save:
            {
                if (_wm.FocusedWorkspace is not { } workspace)
                    return Refused("arrangement", "No focused workspace to record.");

                Arrangement? recorded = Arrangements.Capture(workspace, command.Arrangement, DateTimeOffset.Now);

                if (recorded is null)
                {
                    return Refused("arrangement",
                        $"Nothing tiles on workspace \"{workspace.Name}\", so there is nothing to record.");
                }

                bool replaced = _arrangements.Find(command.Arrangement) is not null;
                _arrangements.Put(recorded);

                if (!_arrangements.Save())
                    return Refused("arrangement", "The arrangements file could not be written; see the log.");

                Log.Info(LogCategory.Wm,
                    $"arrangement \"{recorded.Name}\" {(replaced ? "replaced" : "saved")}: " +
                    $"{recorded.WindowCount} window(s) on workspace \"{workspace.Name}\", layout {recorded.Layout}");

                return new CommandOutcome(new WmResult(true, []));
            }

            case ArrangementAction.Restore:
            {
                if (_arrangements.Find(command.Arrangement) is not { } recorded)
                    return Refused("arrangement", NoSuchArrangement(command.Arrangement));

                CommandOutcome outcome = new(_wm.RestoreArrangement(recorded, rememberLayout, gesture));

                foreach (WmEvent raised in outcome.Result.Events)
                {
                    if (raised is ArrangementRestored restored)
                    {
                        Log.Info(LogCategory.Wm,
                            $"arrangement \"{restored.Name}\" restored on workspace \"{restored.Workspace}\": " +
                            $"{restored.Placed} placed, {restored.Missing} not open, {restored.Kept} other window(s) kept at the end");
                    }
                }

                return outcome;
            }

            case ArrangementAction.Delete:
            {
                if (!_arrangements.Remove(command.Arrangement))
                    return Refused("arrangement", NoSuchArrangement(command.Arrangement));

                if (!_arrangements.Save())
                    return Refused("arrangement", "The arrangements file could not be written; see the log.");

                Log.Info(LogCategory.Wm, $"arrangement \"{command.Arrangement}\" deleted");
                return new CommandOutcome(new WmResult(true, []));
            }

            default:
                return Refused("arrangement", $"Unknown arrangement action {command.Action}.");
        }
    }

    private string NoSuchArrangement(string name) =>
        _arrangements.All.Count == 0
            ? $"No arrangement called \"{name}\"; none are saved yet. " +
              "arrangement --save <name> records the focused workspace's tree."
            : $"No arrangement called \"{name}\". Saved: {string.Join(", ", _arrangements.All.Select(a => a.Name))}.";

    private static CommandOutcome Refused(string command, string reason)
    {
        Log.Warn(LogCategory.Command, $"{command}: {reason}");
        return new CommandOutcome(new WmResult(false, [new CommandRejected(command, reason)]));
    }

    /// <summary>Every saved arrangement, for <c>query arrangements</c>.</summary>
    internal IReadOnlyList<ArrangementInfo> DescribeArrangements() =>
        [.. _arrangements.All.Select(a => new ArrangementInfo(a.Name, a.Workspace, a.WindowCount, a.SavedAt.ToUnixTimeMilliseconds()))];

    private CommandOutcome PinContext(ContextCommand command)
    {
        PinOrigin origin = _commandOrigin is { } from
            ? new PinOrigin(from.Description, from.ConnectionId)
            : PinOrigin.Local;

        long now = Stopwatch.GetTimestamp();
        PinOutcome outcome = _contexts.Pin(command.Context, command.Action, command.Ttl, command.Lease, origin, now);

        if (!outcome.Accepted)
        {
            Log.Warn(LogCategory.Command, $"context: {outcome.Refusal}");
            return new CommandOutcome(new WmResult(false, [new CommandRejected("context", outcome.Refusal!)]));
        }

        Log.Info(LogCategory.Wm,
            $"context \"{command.Context}\" {command.Action.ToString().ToLowerInvariant()} by {origin.Description}" +
            $"{(command.Ttl is { } ttl ? $" for {ttl.TotalSeconds:0.#} s" : "")}{(command.Lease ? ", leased" : "")}");

        if (_suspended)
            Log.Info(LogCategory.Wm, "suspended; the pin takes effect on resume");
        else
            EvaluateContexts(now);

        return new CommandOutcome(new WmResult(true, []));
    }

    /// <summary>
    /// Decides the contexts against the desktop as it is now, and applies whatever
    /// changed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The engine returns nothing when nothing changed and allocates nothing finding
    /// that out, and it declines to look at all unless something marked it dirty or a
    /// linger or time-to-live has come due - so calling this on every tick costs two
    /// comparisons on a quiet desktop. That is rules one and two of
    /// <c>ideas/contexts.md</c>.
    /// </para>
    /// <para>
    /// The order on a change is fixed: the contexts that are leaving run their on-exit
    /// under the configuration they were active in; the effective configuration is
    /// recomputed and applied; the changes are announced; the contexts that are arriving
    /// run their on-enter under the configuration they brought. An on-enter that
    /// changes the desktop marks the engine dirty again and the next tick sees a
    /// desktop with nothing left to change.
    /// </para>
    /// </remarks>
    private void EvaluateContexts(long now)
    {
        if (_contexts.Count == 0) return;

        IReadOnlyList<ContextTransition> transitions = _contexts.Evaluate(ContextFactsNow(), now);
        if (transitions.Count == 0) return;

        // Copied: the engine reuses the list on the next call, and on-exit commands can
        // cause one.
        ContextTransition[] changes = [.. transitions];

        foreach (ContextTransition change in changes)
        {
            Log.Info(LogCategory.Wm,
                $"context \"{change.Name}\" {(change.Active ? "on" : "off")} ({change.Source}: {change.Reason})");
        }

        foreach (ContextTransition change in changes)
        {
            if (change.Active) continue;
            if (FindContext(change.Name) is { } leaving && leaving.Effects.OnExit.Count > 0)
                Execute(leaving.Effects.OnExit);
        }

        ApplyEffectiveConfig();

        foreach (ContextTransition change in changes)
            Publish(new WmResult(true, [new ContextChanged(change.Name, change.Active, change.Source, change.Reason)]));

        foreach (ContextTransition change in changes)
        {
            if (!change.Active) continue;
            if (FindContext(change.Name) is { } arriving && arriving.Effects.OnEnter.Count > 0)
                Execute(arriving.Effects.OnEnter);
        }

        _tray.SetTooltip(TrayTooltip());
    }

    private ContextDefinition? FindContext(string name)
    {
        foreach (ContextDefinition context in _baseConfig.Contexts)
            if (string.Equals(context.Name, name, StringComparison.OrdinalIgnoreCase)) return context;

        return null;
    }

    /// <summary>A pipe connection has ended; whatever it had leased comes off.</summary>
    /// <returns>How many pins were released - the value <c>InvokeAsync</c> wants.</returns>
    private int ReleaseLeases(long connectionId)
    {
        IReadOnlyList<string> released = _contexts.ReleaseLeases(connectionId);
        if (released.Count == 0) return 0;

        Log.Info(LogCategory.Wm,
            $"connection {connectionId} closed; released its lease on {string.Join(", ", released.Select(n => $"\"{n}\""))}");

        if (!_suspended) EvaluateContexts(Stopwatch.GetTimestamp());

        return released.Count;
    }

    /// <summary>
    /// Recomputes the configuration in force from the file and the active contexts, and
    /// applies it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same statements a reload runs after reading the file, minus the file: the
    /// state machine's options, the animation engine's, the rule index, and now the
    /// binding overlay and the workspace homes. Kept as one method so the two paths
    /// cannot drift - a reload calls this too, once it has a new base.
    /// </para>
    /// <para>
    /// Borders are the one thing nothing else would repaint. The colours are read live on
    /// every paint, but only the focused window and windows whose state changes get
    /// painted, so a context turning the border off would leave every unfocused window
    /// wearing one until something happened to it. Repainted here when the effects
    /// differ, which a context flip is the only path to.
    /// </para>
    /// </remarks>
    private void ApplyEffectiveConfig()
    {
        EffectiveConfig effective = ContextCascade.Apply(_baseConfig, _contexts.ActiveDefinitions());
        WindowEffects before = _config.Effects;

        _config = effective.Config;

        _wm.Options = _config.ToWmOptions();
        _animation.Options = _config.Animation;
        if (!_config.Animation.Enabled) _animation.Clear();
        ApplySystemAnimationPreference();

        _rules.Load(_config);
        _bindings.SetOverlay(effective.OverlayBindings);

        if (_wm.Root.Monitors.Count > 0)
        {
            CreateConfiguredWorkspaces();
            RehomeWorkspaces();
        }

        if (before != _config.Effects) RepaintBorders(before.Enabled);

        _layoutDirty = true;
    }

    /// <summary>Puts every managed window's border right after the effects changed.</summary>
    private void RepaintBorders(bool wasEnabled)
    {
        if (!_config.Effects.Enabled)
        {
            if (!wasEnabled) return;

            foreach ((nint handle, WindowNode _) in _windows)
            {
                if (Win32Window.Exists(handle)) WindowActions.ClearBorderColour(handle);
            }

            _borderedWindow = null;
            return;
        }

        WindowNode? focused = _wm.FocusedWindow;

        foreach ((nint handle, WindowNode window) in _windows)
        {
            if (!Win32Window.Exists(handle)) continue;
            ApplyBorder(window, ColourFor(window, ReferenceEquals(window, focused)));
        }

        _borderedWindow = focused;
    }

    /// <summary>
    /// Tells the engine about a window event, for the conditions that watch windows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Before the paused check and before management, because a context is an
    /// observation about the desktop, not an act of arranging it: a slide show that the
    /// rules ignore - which the example config does, deliberately - is exactly the
    /// window the presenting context is about.
    /// </para>
    /// <para>
    /// Cheap-first. Nothing is read unless a context asks about windows, and then the
    /// attributes are read once: the process identity is cached by the platform layer,
    /// the class is one call, the title one more. Title changes are the expensive case -
    /// a playing video retitles itself every second - and that cost is accepted, once,
    /// by the person who wrote a <c>window</c> condition.
    /// </para>
    /// </remarks>
    private void ObserveForContexts(WinEventKind kind, nint handle)
    {
        if (!_contexts.HasWindowConditions) return;

        switch (kind)
        {
            case WinEventKind.Created:
            case WinEventKind.Shown:
            case WinEventKind.Uncloaked:
            case WinEventKind.TitleChanged:
                if (!_contexts.HasPresenceConditions) break;

                // Visible includes cloaked, which is how Shubbak conceals inactive
                // workspaces: a slide show on another workspace is still present.
                if (Win32Window.IsVisible(handle)) _contexts.WindowSeen(handle, ToAttributes(handle));
                else _contexts.WindowGone(handle);
                break;

            case WinEventKind.Destroyed:
            case WinEventKind.Hidden:
                if (_contexts.HasPresenceConditions) _contexts.WindowGone(handle);
                break;

            case WinEventKind.Foreground:
                if (_contexts.HasFocusConditions)
                    _contexts.ForegroundChanged(handle == 0 ? null : ToAttributes(handle));
                break;
        }
    }

    /// <summary>
    /// Reads the desktop into the engine's window sets: at startup, after a reload, and
    /// on resume, which are the three moments events may have been missed.
    /// </summary>
    private void SeedContextFacts()
    {
        if (_contexts.Count == 0) return;

        if (_contexts.HasPresenceConditions)
        {
            foreach (nint handle in Win32Window.EnumerateTopLevel())
            {
                if (Win32Window.IsVisible(handle)) _contexts.WindowSeen(handle, ToAttributes(handle));
            }
        }

        if (_contexts.HasFocusConditions)
        {
            nint foreground = Win32Window.GetForeground();
            _contexts.ForegroundChanged(foreground == 0 ? null : ToAttributes(foreground));
        }

        _contexts.MarkDirty();
    }

    /// <summary>Whether an event from the state machine can change what a context sees.</summary>
    private static bool ConcernsContexts(WmEvent wmEvent) => wmEvent switch
    {
        // Named for what a condition can read: which windows are managed and how, what
        // is focused, what each monitor shows, which monitors there are, the session.
        WindowManaged or WindowUnmanaged or WindowFocused or WindowStateChanged or WindowNativeFullscreenChanged => true,
        WorkspaceActivated or WorkspaceCreated or WorkspaceDestroyed or WorkspaceMoved => true,
        MonitorAdded or MonitorRemoved or MonitorChanged or EnvironmentChanged => true,
        _ => false,
    };

    /// <summary>What one line of a diagnostic report says about the contexts.</summary>
    private string DescribeContexts()
    {
        if (_contexts.Count == 0) return "(none declared)";

        IReadOnlyList<ContextReport> report = ReportContexts();
        var lines = new System.Text.StringBuilder();

        foreach (ContextReport context in report)
        {
            lines.Append(CultureInfo.InvariantCulture,
                $"- **{context.Name}**: {(context.Active ? "active" : "inactive")} ({context.Source}: {context.Reason})");

            if (context.External) lines.Append(", external");
            if (context.Pin is { } pin) lines.Append(CultureInfo.InvariantCulture, $", pinned {pin} by {context.SetBy}");
            if (context.ExpiresInMs is { } left) lines.Append(CultureInfo.InvariantCulture, $", expires in {left / 1000.0:0.#} s");
            if (context.Leased) lines.Append(", leased");
            if (context.LingerRemainingMs is { } linger) lines.Append(CultureInfo.InvariantCulture, $", lingering {linger} ms");

            lines.AppendLine();
        }

        return lines.ToString().TrimEnd();
    }

    /// <summary>
    /// Brings a window the tree does not know about back into view.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The recovery path for a genuinely lost window: one excluded by a rule, one
    /// cloaked by the shell on another virtual desktop, or one left cloaked by a
    /// daemon that was killed before it could undo the concealment. None of them are
    /// in the tree, so no ordinary focus command can reach them.
    /// </para>
    /// <para>
    /// Undoing the concealment first and asking questions second. A cloaked window can
    /// be given the foreground and stay invisible, which looks exactly like the
    /// command having done nothing.
    /// </para>
    /// <para>
    /// <b>Adoption is deliberately not attempted here.</b> Uncloaking raises
    /// <c>EVENT_OBJECT_UNCLOAKED</c> and taking the foreground raises
    /// <c>EVENT_SYSTEM_FOREGROUND</c>; both already route to <see cref="TryManage"/>
    /// on a later tick, through the same path every other window arrives by. Calling
    /// it again from here would be redundant, and worse, it would be racing: the
    /// shell's uncloak is a cross-process call, so <c>DWMWA_CLOAKED</c> can still
    /// report the old value on the very next instruction, and the filter would reject
    /// the window as cloaked immediately after uncloaking it. Letting the event carry
    /// it means the question is asked once the state has settled.
    /// </para>
    /// <para>
    /// The set-aside mark is cleared, which is the one thing the event path cannot do
    /// for itself in time. A window set aside at startup is
    /// <see cref="WindowRegistry.AlreadyDecided"/>, so <see cref="TryManage"/> would
    /// return before looking at anything - and the window would be revealed, focused,
    /// and still never managed. Showing itself is exactly the evidence that was
    /// missing when it was set aside.
    /// </para>
    /// <para>
    /// An exclusion is left in place. A window kept out by the user's own rule should
    /// not quietly start being tiled because they went looking for it; toggle-managed
    /// is the deliberate way to overrule that.
    /// </para>
    /// </remarks>
    private void RevealWindow(string payload)
    {
        if (!long.TryParse(payload, CultureInfo.InvariantCulture, out long raw)) return;

        var handle = (nint)raw;

        if (!Win32Window.Exists(handle))
        {
            Log.Info(LogCategory.Wm, $"reveal: 0x{handle:X} is no longer a window");
            return;
        }

        WindowCommitter.Revive(handle);

        if (Win32Window.IsMinimised(handle)) WindowActions.Restore(handle);

        _windows.NoLongerSetAside(handle);

        WindowActions.Focus(handle);

        Log.Info(LogCategory.Wm,
            $"revealed 0x{handle:X} \"{Win32Window.GetTitle(handle).Truncate(40)}\" " +
            $"[{Win32Window.GetClassName(handle)}]");
    }

    /// <summary>
    /// Announces a named gesture to whichever clients are listening.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The daemon does not know or care what the name means. That is the point: it is
    /// how user interface lives outside this process without this process growing a
    /// command for each program that might implement it.
    /// </para>
    /// <para>
    /// Foreground rights are offered before the announcement, not after. A client
    /// raising a window in response is not the foreground process and has not received
    /// the keystroke - this daemon swallowed it - so Windows would otherwise refuse its
    /// SetForegroundWindow and silently demote it to a taskbar flash.
    /// </para>
    /// <para>
    /// Offered, and not more than that. A process may only give away a right it holds,
    /// and a background daemon that never owns the foreground usually holds nothing to
    /// give, so this call frequently fails - and fails silently, because the client's
    /// SetForegroundWindow still returns TRUE while doing nothing. Clients must
    /// therefore not depend on it: Dalil attaches input queues itself, the same way
    /// <see cref="WindowActions.Focus"/> has always done here. This stays because it
    /// costs one call and does work in the cases where the daemon does hold the right.
    /// </para>
    /// <para>
    /// Said out loud when nobody is listening. A signal with no subscriber is a
    /// keybinding that does nothing, which is indistinguishable from a broken one -
    /// and the usual cause is simply that the program meant to handle it is not
    /// running.
    /// </para>
    /// </remarks>
    private void RaiseSignal(string payload)
    {
        string[] parts = payload.Split('\t');
        string name = parts[0];

        if (_ipc is not { } ipc || !ipc.HasSubscribers(IpcProtocol.SignalTopic))
        {
            Log.Info(LogCategory.Ipc,
                $"signal \"{name}\" raised, but no client is subscribed to '{IpcProtocol.SignalTopic}'. " +
                "Nothing will happen until one connects.");
            return;
        }

        foreach (nint pipe in ipc.SubscriberPipeHandles(IpcProtocol.SignalTopic))
            Win32Foreground.AllowForeground(Win32Foreground.ProcessIdOfPipeClient(pipe));

        Log.Debug(LogCategory.Ipc, $"signal \"{name}\" -> {ipc.ClientCount} client(s)");

        // Written by the type the clients read it with, so the two cannot drift.
        ipc.Publish(IpcProtocol.SignalTopic, SignalPayload.Payload(name, parts.Skip(1)));
    }

    /// <summary>Runs a command, detached.</summary>
    private static void ShellExecute(string commandLine)
    {
        try
        {
            (string file, string arguments) = SplitCommandLine(commandLine);

            // A bare name that is also a program shipped beside this one means that
            // program - see ResolveBeside for why it is not left to the PATH search.
            if (ResolveBeside(file) is { } beside)
            {
                Log.Debug(LogCategory.Command, $"'{file}' resolved beside the window manager: {beside}");
                file = beside;
            }

            bool direct = CanLaunchDirectly(file);

            using var process = new Process();
            process.StartInfo = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = !direct,

                // Only honoured on the direct path; the shell ignores it. That is a
                // behaviour change for a console program launched by full path, which
                // used to show a window despite this being set. The setting says what
                // was always wanted.
                CreateNoWindow = true,
            };

            process.Start();
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory.Command,
                $"shell-exec failed: {commandLine}. A bare name is searched for beside the window manager and then on PATH; " +
                "a path must exist. Run `shubbak check-config` for the configuration side, and the log for this side.", ex);
        }
    }

    /// <summary>
    /// The program of that name beside this executable, if there is one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bar, the palette and the watcher are installed beside the window manager,
    /// and a config file names them by bare name: <c>startup-command "taj"</c>. Left
    /// to the shell, that is a PATH search - which finds whichever <c>taj.exe</c> is
    /// first on PATH, and finds nothing in the two cases that matter most.
    /// </para>
    /// <para>
    /// First, straight after an install: the terminal the window manager was started
    /// from has the PATH it was born with, so the directory the installer or winget
    /// just added is not on it, the bar does not start, and the log is the only thing
    /// that says why. Second, two copies on one machine - a portable one and an
    /// installed one, or two versions - where the bar that starts should be the one
    /// that shipped with the window manager that started it, not the one that happens
    /// to sort first.
    /// </para>
    /// <para>
    /// So a bare name is looked for beside this executable first. When it is there, the
    /// result is a full path, which also takes the fast route through
    /// <see cref="CanLaunchDirectly"/> rather than the shell. When it is not - a bare
    /// <c>notepad</c>, say - nothing changes and the shell searches PATH as before.
    /// <c>Environment.ProcessPath</c> may be a symlink, as it is under winget; the
    /// sibling of a symlink is another symlink, and both resolve when started.
    /// </para>
    /// </remarks>
    internal static string? ResolveBeside(string file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;

        // Anything with a directory, a drive or a relative segment is a path, and a
        // path means exactly what it says.
        if (file.AsSpan().IndexOfAny(@"\/:") >= 0) return null;

        string name = file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file : file + ".exe";

        if (Path.GetDirectoryName(Environment.ProcessPath) is not { Length: > 0 } directory)
            return null;

        string candidate = Path.Combine(directory, name);
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Whether a target can be started directly rather than through the shell.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every startup command went through <c>ShellExecuteEx</c>, which is what
    /// <c>UseShellExecute</c> means, and it is slow: launching the bar took
    /// <b>2,126 ms</b> of a 2,472 ms startup on the author's machine - 86% of it -
    /// and the bar had not begun running when the call returned, so none of that time
    /// was the bar starting. It was all shell overhead.
    /// </para>
    /// <para>
    /// <c>CreateProcess</c>, which is what the direct path uses, takes milliseconds.
    /// It cannot do everything the shell can, so it is used only where it is
    /// definitely equivalent: an executable, named by a full path, that exists.
    /// </para>
    /// <para>
    /// Everything else keeps the shell, and needs it. A <c>.bat</c> or <c>.cmd</c>
    /// requires a command processor; a <c>.lnk</c> needs resolving; a URL or a
    /// document needs a verb looked up; and a bare name like <c>notepad</c> needs a
    /// path search this deliberately does not attempt.
    /// </para>
    /// </remarks>
    internal static bool CanLaunchDirectly(string file)
    {
        if (string.IsNullOrWhiteSpace(file)) return false;

        // A relative or bare name would have to be resolved, and resolving it the same
        // way the shell does is exactly the work being avoided.
        if (!Path.IsPathFullyQualified(file)) return false;

        if (!string.Equals(Path.GetExtension(file), ".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        // Checked last: it touches the disk, and the cheap tests above rule out most
        // of what reaches here.
        return File.Exists(file);
    }

    private static (string File, string Arguments) SplitCommandLine(string commandLine)
    {
        commandLine = commandLine.Trim();

        if (commandLine.StartsWith('"'))
        {
            int close = commandLine.IndexOf('"', 1);

            if (close > 0)
                return (commandLine[1..close], commandLine[(close + 1)..].Trim());

            // A quote opened and never closed. Falling through to the space split was
            // worse than useless: it returned the opening quote as part of the path,
            // so `"C:\Program Files\app.exe` launched `"C:\Program` and failed with a
            // message naming a file nobody had typed.
            //
            // Quoting is the user saying the path contains spaces, so the remainder is
            // all path and there are no arguments. That is the only reading that can
            // still start the program they meant.
            return (commandLine[1..], string.Empty);
        }

        int space = commandLine.IndexOf(' ', StringComparison.Ordinal);
        return space < 0
            ? (commandLine, string.Empty)
            : (commandLine[..space], commandLine[(space + 1)..]);
    }

    // ---- layout ------------------------------------------------------------

    private void ApplyLayout()
    {
        // Before the rectangles are computed, not after, because what this decides is
        // one of the inputs: a window the application has taken full-screen is given
        // the monitor instead of its tile. Doing it here as well as on the timer is
        // what makes entering full-screen exact - the pass that would otherwise drag
        // the window back into its tile is the pass that first asks the question.
        //
        // Nothing is marked dirty from here. A pass is already under way, and the
        // answer is consulted by the very next line.
        //
        // The timer is stamped so the poll does not repeat work this pass has just
        // done. On a busy desktop layouts arrive faster than the poll interval and it
        // never fires at all, which is correct: every one of those passes asked.
        //
        // Unlike the poll, this is not withheld while suspended, because it follows the
        // layout rather than the clock and a suspended daemon still lays out when it is
        // told to - the promise suspension makes is about the hooks and the periodic
        // work, not about refusing instructions. Measured: `wm-redraw` while suspended
        // runs a pass. Which is the case that wants this most, since the window that
        // would otherwise be dragged out of full-screen by that pass is very likely the
        // game the user suspended for.
        DetectNativeFullscreen();
        _lastNativeFullscreenTicks = Stopwatch.GetTimestamp();

        // Zeroed per pass, so a slow-tick report quotes this pass's commit and focus
        // rather than the last pass that happened to make them.
        _lastCommitMs = 0;
        _lastFocusMs = 0;

        IReadOnlyList<Placement> placements = _wm.ComputePlacements();

        // Taken once and reset here rather than at the end, so a pass that throws does
        // not leave the next one wearing a reason that has already been spent.
        AnimationKind movementKind = _pendingLayoutKind;
        _pendingLayoutKind = AnimationKind.WindowMove;

        _commitScratch.Clear();

        // Visible windows first, because scheduling them is what starts a motion and
        // whether one started decides what happens to the windows that are leaving.
        foreach (Placement placement in placements)
            if (placement.Visible) Schedule(placement, movementKind);

        ConcealOutgoing(placements);

        CommitScheduled(placements.Count);
        TraceLayout(placements);
        FocusIfDisplayed();

        ApplyFocusBorder(geometryChanged: true);
    }

    /// <summary>Takes every window that should be off screen off it.</summary>
    /// <remarks>
    /// <para>
    /// Concealment is not a separate call: <c>Commit</c> hides any placement marked
    /// invisible, and does it in the same transaction that positions it. So the way
    /// to delay a window leaving the screen is to hold its placement back, not to
    /// hold back a conceal - which is why an earlier attempt at this that only moved
    /// the explicit <c>Conceal</c> changed nothing at all. The commit was doing it.
    /// </para>
    /// <para>
    /// Immediately when the pass starts no motion, because revealing the arriving
    /// workspace while the departing one was still up showed both at once for a
    /// frame - two sets of windows overlapping, which is the moment the user notices
    /// and the hardest one to photograph.
    /// </para>
    /// <para>
    /// Held back when the pass did start one, because then both being on screen is
    /// the animation rather than an artifact of it. Moving a workspace to the other
    /// monitor animates its windows across; hiding the workspace they are coming to
    /// cover at the start of that left the destination bare for the whole flight, so
    /// the arriving window slid onto empty desktop instead of over the windows it was
    /// replacing. A hundred and twenty milliseconds, and clearly wrong to look at.
    /// </para>
    /// <para>
    /// The list is replaced rather than added to, so a later pass that decides one of
    /// these should stay after all simply drops it.
    /// </para>
    /// </remarks>
    private void ConcealOutgoing(IReadOnlyList<Placement> placements)
    {
        _deferredConceal.Clear();

        // Outgoing windows stop travelling first, and only then is it asked whether
        // anything is still moving. The other order is a trap: removing the last
        // animating track after deciding to defer leaves a deferral waiting for a
        // motion that has already ended, and no motion ever "ends" to release it.
        // That stranded a window visible on a hidden workspace until something
        // unrelated concealed it.
        foreach (Placement placement in placements)
            if (!placement.Visible) _animation.Remove(placement.Window.Handle);

        bool animating = _animation.IsAnimating;
        int outgoing = 0;

        foreach (Placement placement in placements)
        {
            if (placement.Visible) continue;

            outgoing++;

            if (animating)
                _deferredConceal.Add(placement);
            else
                _commitScratch.Add(placement);
        }

        // Which branch was taken is invisible in the result - the same window ends up
        // hidden either way, a tenth of a second apart - and telling them apart from
        // the log is what this bug needed twice.
        if (outgoing > 0 && Log.IsEnabled(LogLevel.Debug))
        {
            Log.Debug(LogCategory.Layout,
                $"conceal {(animating ? "deferred" : "now")} for {outgoing} window(s)");
        }
    }

    /// <summary>Takes the windows a finished motion was covering off screen.</summary>
    /// <remarks>
    /// Re-checked against the tree rather than trusted, because the motion may have
    /// run for several frames and a window that was leaving when it started can have
    /// been focused, moved or released since. The deferred list says what to look at,
    /// not what to do.
    /// </remarks>
    private void FlushDeferredConceal()
    {
        if (_deferredConceal.Count == 0) return;

        foreach (Placement placement in _deferredConceal)
        {
            nint handle = (nint)placement.Window.Handle;
            WindowNode? window = _windows.TryGet(handle, out WindowNode? found) ? found : null;

            if (!ShouldStillConceal(window)) continue;

            // Hidden, then still positioned - the same order Commit uses. A window on
            // an inactive workspace has a rectangle like any other, so that showing
            // the workspace shows a finished arrangement rather than a frame of
            // windows piled at wherever they were last seen.
            _committer.Conceal(handle);
            _committer.CommitOne(handle, placement.Rect);
        }

        _deferredConceal.Clear();
    }

    /// <summary>
    /// Whether a window queued for concealment should still be concealed now the
    /// motion has finished.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A motion runs for a tenth of a second, which is long enough for the reason to
    /// expire. Two ways it does, and both would be worse than the artifact deferring
    /// was meant to fix.
    /// </para>
    /// <para>
    /// A window released mid-flight is no longer Shubbak's to hide; concealing it
    /// would leave it cloaked with nothing tracking it, which is the state
    /// <c>shubbak restore</c> exists to clean up. That is <see langword="null"/> here,
    /// because the registry no longer knows the handle.
    /// </para>
    /// <para>
    /// A workspace switched back to during the motion puts the window on screen
    /// again, and the queued instruction is then simply stale.
    /// </para>
    /// </remarks>
    internal static bool ShouldStillConceal(WindowNode? window) =>
        window is not null && !window.IsOnADisplayedWorkspace;

    /// <summary>
    /// Whether the system's choice of foreground window should become Shubbak's.
    /// </summary>
    /// <param name="window">The managed window that took the foreground.</param>
    /// <param name="concealed">
    /// Whether that window is, at this instant, actually off screen. Kept in the
    /// signature because it is the obvious discriminator and it does not work; see
    /// below, so that the next reader does not spend an afternoon rediscovering it.
    /// </param>
    /// <remarks>
    /// <para>
    /// Yes, always, for any window Shubbak manages. Clicking a window's taskbar
    /// button is how you go to a window when you cannot remember which workspace it
    /// is on, and a concealed window keeps its taskbar button precisely so that it
    /// can be. Following the foreground is what makes that work: focusing a window on
    /// a hidden workspace activates that workspace, and the window is revealed as
    /// part of the switch.
    /// </para>
    /// <para>
    /// This was briefly restricted to windows already on a displayed workspace, to
    /// fix a real bug: switching to an empty workspace and launching something put it
    /// on the workspace just left. An empty workspace has nothing to hold the
    /// foreground, so it stays on the window Shubbak just concealed, and the launcher
    /// handing it back reads as "go to that window" - which activates its workspace
    /// and unwinds the switch.
    /// </para>
    /// <para>
    /// The restriction fixed that and broke the taskbar, which is the more valuable
    /// of the two. Both were tried against the concealment state and it does not
    /// separate them: <c>SwitchToThisWindow</c> on a concealed window raises the
    /// foreground event without uncloaking, so at the moment the event arrives a
    /// taskbar activation and a fallback are indistinguishable. Measured, not assumed.
    /// </para>
    /// <para>
    /// The empty-workspace bug is therefore not fixed here, and must not be. It is
    /// fixed at the cause instead, by <see cref="ReleaseStaleForeground"/>: stop
    /// leaving the system's foreground on a window when the tree has nothing focused,
    /// so there is no stale foreground for Windows to return to and no ambiguous
    /// event to have to judge.
    /// </para>
    /// </remarks>
    internal static bool ShouldFollowForeground(WindowNode? window, bool concealed)
    {
        _ = concealed;

        return window is not null;
    }

    /// <summary>
    /// Whether a window Shubbak manages is holding the system foreground it should
    /// no longer have.
    /// </summary>
    /// <param name="foreground">The managed window the system reports as foreground.</param>
    /// <param name="focused">The window the tree believes is focused, if any.</param>
    /// <remarks>
    /// <para>
    /// Asked only after the tick's events have been drained, which is what makes the
    /// answer safe. Had the user genuinely chosen this window, its foreground event
    /// would already have been followed and it would be the focused one; that it is
    /// not means nothing put it there on purpose.
    /// </para>
    /// <para>
    /// Deliberately says nothing about whether the window is on screen. That test was
    /// the first version of this rule and it is the wrong one - see
    /// <see cref="ReleaseStaleForeground"/>.
    /// </para>
    /// </remarks>
    internal static bool IsStaleForeground(WindowNode? foreground, WindowNode? focused) =>
        foreground is not null && !ReferenceEquals(foreground, focused);

    /// <summary>
    /// Decides whether one window is animated to its new rectangle or simply placed
    /// there, and queues it accordingly.
    /// </summary>
    private void Schedule(Placement placement, AnimationKind movementKind)
    {
        nint handle = (nint)placement.Window.Handle;

        // Hidden windows are never animated: moving something the user cannot see is
        // wasted work, and it would keep the animation engine busy for every window on
        // every inactive workspace. They are still committed, so they hold a correct
        // rectangle for when the workspace is shown.
        if (!placement.Visible)
        {
            _commitScratch.Add(placement);
            return;
        }

        // A maximised window is Windows's to size, and is never animated. The committer
        // realises Maximised as the desktop's own maximise; a frame-by-frame resize
        // landing on the window while that maximise is being applied cancels it - the
        // window ended the motion at the work area and un-zoomed, and the maximise
        // detection then put the tree back to tiling. Windows animates its own
        // maximise anyway. The reveal still happens, as below.
        if (placement.Window.State == WindowState.Maximised)
        {
            _committer.Reveal(handle);
            _animation.Remove(placement.Window.Handle);
            _commitScratch.Add(placement);
            return;
        }

        // The other direction. A window still carrying the desktop's maximise flag -
        // toggle-maximized back to tiling, Win+Down, a window that arrived maximised -
        // is placed rather than animated, because only Commit clears the flag, and it
        // does so with the restored rectangle in hand; frames sent to a zoomed window
        // are the black strip along the top. One style read per visible placement.
        if (Win32Window.IsMaximised(handle))
        {
            _committer.Reveal(handle);
            _animation.Remove(placement.Window.Handle);
            _commitScratch.Add(placement);
            return;
        }

        // Visibility is applied here, separately from geometry, because an animated
        // window never reaches Commit - the animation engine drives it frame by frame
        // instead. Leaving the reveal to Commit meant a window whose position changed
        // was animated into place while still concealed, so a workspace that had been
        // switched away from came back empty.
        _committer.Reveal(handle);

        // Where the window is now: mid-flight position if it is already moving,
        // otherwise where the committer believes it to be.
        //
        // Measured as the visible frame, because that is what a layout rectangle
        // describes. GetWindowRect includes the window's shadow, so comparing it
        // against the target reported a difference for every shadowed window even when
        // it had not moved at all - and a focus change re-runs the layout, so every
        // focus change animated the window out by the width of its own shadow and back.
        //
        // Asked of the committer rather than of Windows, because every placement is
        // posted and the window reports its old rectangle until its thread gets to the
        // new one. Read raw, a window whose final frame was posted a moment ago was
        // animated to the same target again from where it had been - and when its
        // thread caught up it applied the first instruction, jumped back for the
        // second's early frames and travelled again: a new window shrinking into its
        // tile, growing, shrinking, growing and shrinking. See CurrentBounds.
        Rect current = _animation.TryGetCurrent(placement.Window.Handle, out Rect inFlight)
            ? inFlight
            : _committer.CurrentBounds(handle);

        AnimationKind kind = current.IsEmpty ? AnimationKind.WindowOpen : movementKind;

        // Firefox restored two windows 830 ms apart. The first one's last check
        // was already due as it shrank to make room for the second. Give the new
        // tile its own checks. Compare *targets*, not the actual frame: a window
        // refusing a resize must not restart its watch on every attempted repair.
        bool arriving = _windows.TakeArriving(handle);
        if (arriving || (placement.Window.IsTiled && !placement.Window.IsNativeFullscreen &&
            PlacementDrift.OverflowsTile(_committer.LastTarget(handle), placement.Rect)))
        {
            WatchForDrift(handle);
        }

        // A window joining the layout for the first time.
        //
        // Placed rather than animated unless asked otherwise, because the rectangle it
        // would travel from is whatever size the application opened at - it was never
        // part of the arrangement, so the motion describes nothing that happened. It is
        // also the most expensive animation there is: a window that relays out its
        // contents on every resize does so once per frame, which File Explorer makes
        // very obvious.
        //
        // When it is wanted, it uses the window-open profile rather than window-move,
        // so the two can be tuned apart - and even then only when the window opened
        // somewhere the motion can honestly be said to start from. See
        // OpeningIsWorthAnimating.
        if (arriving)
        {
            if (!_config.Animation.AnimateNewWindows ||
                !OpeningIsWorthAnimating(current, placement.Window.Monitor?.Bounds))
            {
                _animation.Remove(placement.Window.Handle);

                // Out of sight until the placement about to be posted has landed, if
                // asked. Only for a window that is placed rather than animated: an
                // arrival animation is a motion from where the window appeared, and
                // hiding its start would show a window materialising mid-journey. The
                // veil goes on before the post, so that if the window's thread gets to
                // the move first the window is already invisible when it moves.
                if (_config.ConcealUntilPlaced) _committer.Veil(handle);

                _commitScratch.Add(placement);
                return;
            }

            kind = AnimationKind.WindowOpen;
        }

        if (_animation.Retarget(placement.Window.Handle, current, placement.Rect, kind))
        {
            if (Log.IsEnabled(LogLevel.Trace))
                Log.Trace(LogCategory.Animation, $"retarget 0x{handle:X} {current} -> {placement.Rect} ({kind})");

            // Raised here, because an animated window never reaches Commit and Commit
            // is where Raise is otherwise honoured. The layout engine sets it for
            // exactly two things - a fullscreen or maximised window, and the focused
            // window in a layout whose rectangles overlap, which is monocle - so
            // entering any of those did not bring the window forward whenever the
            // rectangle also moved. Which is almost always: a window already in the
            // right place is not animated at all, so the feature worked only in the
            // cases where it was not needed.
            //
            // Before the motion rather than after it. A window travelling to the front
            // should be in front while it travels.
            if (placement.Raise) WindowCommitter.Raise(handle);

            // Animated: the tick loop drives the geometry from here.
            return;
        }

        _commitScratch.Add(placement);
    }

    /// <summary>
    /// Whether a window joining the layout has anywhere honest to travel from, so
    /// that <c>animate-new-windows</c> shows an opening rather than a journey.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reasoning above - that the rectangle a new window would travel from was
    /// never part of the arrangement - does not stop being true when the animation is
    /// asked for. It only becomes acceptable, because over a short distance the motion
    /// reads as the window arriving in its tile rather than as a claim about where it
    /// used to be.
    /// </para>
    /// <para>
    /// Over a long one it does not. The reported case: Firefox was killed with two
    /// windows on two monitors and restarted. It reopened both at its own remembered
    /// positions, one per monitor, and Shubbak adopted them 485 ms apart onto the same
    /// workspace - so the second was animated from full-screen on one display into
    /// half of the other. What the user saw was a tile sitting empty beside a
    /// half-width window, then a window flying in from the next monitor to fill it.
    /// Two symptoms, one motion, and neither of them describes anything that happened.
    /// </para>
    /// <para>
    /// So the animation is kept for a window that opened on the display it is being
    /// tiled onto, which is the case it was added for - Win+E on the monitor you are
    /// working on - and withheld otherwise, falling back to the placement that is the
    /// default anyway. Judged on the origin's centre rather than on containment,
    /// because a window straddling a monitor edge still opened on the display it is
    /// mostly on.
    /// </para>
    /// <para>
    /// An empty origin is not a position. It is a window with no rectangle yet, and
    /// animating from it means starting at the top-left of the virtual desktop, which
    /// is the same long flight by another route.
    /// </para>
    /// <para>
    /// A null monitor means the question cannot be answered - the node is not under
    /// one, which the tree should not permit. Nothing is withheld on the strength of a
    /// fact we do not have, so this keeps the configured behaviour.
    /// </para>
    /// </remarks>
    /// <param name="origin">Where the window is now, as a visible frame.</param>
    /// <param name="destinationMonitor">Bounds of the monitor it is being placed on.</param>
    internal static bool OpeningIsWorthAnimating(Rect origin, Rect? destinationMonitor)
    {
        if (origin.IsEmpty) return false;
        if (destinationMonitor is not { } monitor || monitor.IsEmpty) return true;

        return monitor.Contains(origin.CenterX, origin.CenterY);
    }

    /// <summary>Moves every window that is not being animated.</summary>
    private void CommitScheduled(int total)
    {
        if (_commitScratch.Count == 0) return;

        long started = Stopwatch.GetTimestamp();

        int moved = _committer.Commit(_commitScratch, static p => (nint)p.Window.Handle);

        _lastCommitMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _commitDuration.Record(_lastCommitMs);

        if (moved > 0 && Log.IsEnabled(LogLevel.Debug))
        {
            Log.Debug(LogCategory.Layout,
                $"placed {moved}/{total} windows, {_animation.ActiveCount} animating");
        }
    }

    /// <summary>
    /// Records what the layout wanted and what the desktop actually shows.
    /// </summary>
    /// <remarks>
    /// A window that is visible when it should not be is either mis-decided by the
    /// layout or mis-applied afterwards, and there is no way to tell which from the
    /// outside. This is the only place both answers appear together.
    /// </remarks>
    private static void TraceLayout(IReadOnlyList<Placement> placements)
    {
        if (!Log.IsEnabled(LogLevel.Trace)) return;

        foreach (Placement placement in placements)
        {
            nint handle = (nint)placement.Window.Handle;

            Log.Trace(LogCategory.Layout,
                $"  0x{handle:X} \"{placement.Window.Identity.Title.Truncate(24)}\" " +
                $"ws={placement.Window.Workspace?.Name ?? "-"} " +
                $"want={(placement.Visible ? "shown" : "hidden")} " +
                $"is={(Win32Window.IsVisible(handle) ? "visible" : "invisible")}/" +
                $"{Win32Window.GetCloakState(handle)} {placement.Rect}");
        }
    }

    /// <summary>
    /// Brings the focused window to the foreground, if the layout just put it on screen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// After geometry, because focusing a window that is about to move makes it flash
    /// at its old position first.
    /// </para>
    /// <para>
    /// Only ever to a window the layout just decided to show. Adoption focuses each
    /// window it takes on, so at startup the focused window is whichever one the
    /// enumeration happened to reach last - frequently on a workspace that is not
    /// displayed. Forcing that to the foreground raised it over the workspace the user
    /// was actually looking at, and the resulting foreground event then switched the
    /// desktop to that workspace, where nothing had been placed yet.
    /// </para>
    /// <para>
    /// And, when the focused window is the same one the previous pass saw, only from a
    /// window of Shubbak's own, from the shell, or from nothing. A pass that is serving
    /// a change of focus - a workspace switch, a focus key, a window arriving or
    /// leaving - is carrying out something the user asked for, and may take the
    /// foreground from whatever has it; <see cref="ResolveTarget"/> explains that
    /// moving focus out of an unmanaged window is exactly how such a window is left. A
    /// pass that changes nothing about focus is housekeeping - the work area shrank
    /// under a bar, a window drifted or left full-screen, a title changed - and has no
    /// such licence. Taking the foreground then means taking it from an application's
    /// own dialog, a menu, the Start menu, an elevated Task Manager, or the command
    /// palette, which is Shubbak's own and a tool window by design. On a desktop still
    /// settling after logon, the second bar registering its strip a second or two in
    /// was enough: the resulting pass took the keyboard back from the palette within a
    /// second of it opening, every time, and the palette read that as the user having
    /// left.
    /// </para>
    /// </remarks>
    private void FocusIfDisplayed()
    {
        WindowNode? focused = _wm.FocusedWindow;

        // Recorded before any of the early returns, so a pass that finds the system
        // already agreeing with the tree still counts as having seen this window.
        // Following a click to a managed window raises exactly such a pass, and if it
        // did not update the record the next housekeeping pass would read the click as
        // a change of focus still owed.
        bool servingAFocusChange = !ReferenceEquals(focused, _focusedAtLastPass);
        _focusedAtLastPass = focused;

        // Nothing to raise: no focused window, or a focused window that is minimised.
        // The second is deliberate on the tree's side - minimising the only window on
        // a workspace leaves focus on it so that the same key brings it back - and
        // raising it here would undo the minimise, because Focus restores a minimised
        // window before activating it. That happened whenever the foreground had gone
        // somewhere this pass may take it from: the desktop on one monitor, the focus
        // sink on two. Either way the workspace is showing nothing, and the keyboard
        // goes where it goes for an empty workspace.
        if (!HasSomethingToRaise(focused))
        {
            ReleaseStaleForeground();
            return;
        }

        if (!focused.IsOnADisplayedWorkspace) return;

        nint foreground = Win32Window.GetForeground();
        if (foreground == (nint)focused.Handle) return;

        // The focus sink counts as the shell here: a surface nobody is working in,
        // holding the keyboard only because nothing else was. A window arriving on the
        // empty workspace is a change of focus and would take it anyway; this is for
        // the pass after a hand-off the application refused, which must be free to try
        // again rather than leave the keyboard on a window that does nothing with it.
        if (!MayTakeForegroundFrom(
                foreground, servingAFocusChange, _windows.IsManaged(foreground),
                WindowFilter.IsShellWindow(foreground) || _sink.Is(foreground)))
        {
            if (Log.IsEnabled(LogLevel.Trace))
            {
                Log.Trace(LogCategory.Layout,
                    $"leaving the foreground with 0x{foreground:X} [{Win32Window.GetClassName(foreground)}]: not ours, and nothing about focus changed");
            }

            return;
        }

        long started = Stopwatch.GetTimestamp();

        WindowActions.Focus((nint)focused.Handle);

        _lastFocusMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _focusDuration.Record(_lastFocusMs);
    }

    /// <summary>The focused window the previous layout pass saw, if any.</summary>
    /// <remarks>
    /// Compared by reference. A node lives as long as its window is managed, so the
    /// same node on two consecutive passes means the same window, and a window that
    /// left and came back is a new node and reads as a change.
    /// </remarks>
    private WindowNode? _focusedAtLastPass;

    /// <summary>
    /// Whether the tree's focused window is one a layout pass should bring to the
    /// front.
    /// </summary>
    /// <param name="focused">The focused window, or null for none.</param>
    /// <remarks>
    /// <para>
    /// Not when there is none, and not when it is minimised. The tree keeps focus on
    /// the only window of a workspace when that window is minimised, so that the key
    /// which put it away brings it back (<c>toggle-minimized</c> remembers it, but the
    /// direct reading of the command has to hold as well). That is a fact about where
    /// the next command lands, not an instruction to show the window - and
    /// <c>WindowActions.Focus</c> restores a minimised window on its way to activating
    /// it, so reading it as one undid the minimise on the very next pass.
    /// </para>
    /// <para>
    /// Pure, so the rule can be stated in a test. Judged on the tree's state rather
    /// than on <c>IsIconic</c>, because the two disagree for a moment in both
    /// directions - Windows told the tree first, or the tree told Windows first - and
    /// the tree's state is what the user asked for.
    /// </para>
    /// </remarks>
    internal static bool HasSomethingToRaise([NotNullWhen(true)] WindowNode? focused) =>
        focused is not null && focused.State != WindowState.Minimised;

    /// <summary>
    /// Whether a layout pass may take the foreground away from the window that has it.
    /// </summary>
    /// <param name="foreground">The window in front, or zero for none.</param>
    /// <param name="servingAFocusChange">
    /// Whether the tree's focused window differs from the one the previous pass saw.
    /// </param>
    /// <param name="managed">Whether the window in front is one Shubbak manages.</param>
    /// <param name="shell">Whether it is the desktop or the shell's own surface.</param>
    /// <remarks>
    /// Pure, so the rule can be held to account. Serving a change of focus, from
    /// anything; otherwise from nothing, from the shell, and from a window of Shubbak's
    /// own - never from a window somebody else put in front.
    /// </remarks>
    internal static bool MayTakeForegroundFrom(nint foreground, bool servingAFocusChange, bool managed, bool shell) =>
        servingAFocusChange || foreground == 0 || managed || shell;

    /// <summary>
    /// Puts the system foreground somewhere harmless when the tree says nothing is
    /// focused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Displaying an empty workspace leaves nothing to focus, and Shubbak used to
    /// stop there. The system's foreground stayed on whatever had it, and Windows
    /// hands that back the instant anything else releases the foreground. A launcher
    /// opening and closing is enough, and a launcher is precisely what someone does
    /// next on an empty workspace.
    /// </para>
    /// <para>
    /// It arrives as an ordinary foreground event for a window Shubbak manages, which
    /// is indistinguishable from clicking that window's taskbar button - measured, on
    /// a live desktop, by activating a concealed window and watching it raise the
    /// event without uncloaking. So it cannot be filtered out at the far end, and an
    /// attempt to do that broke the taskbar instead. The cause has to be removed:
    /// when the tree has no focused window, no window Shubbak manages may hold the
    /// system foreground.
    /// </para>
    /// <para>
    /// Where to put it instead took two attempts. The desktop was first, on the
    /// reasoning that it belongs to no workspace and is always there. It is also never
    /// chosen: Windows hands the foreground back to the window that was active before
    /// the one letting go, and if that is not eligible it walks the stacking order
    /// from the top - and the desktop is at the bottom and skipped besides. On one
    /// monitor every candidate above it was concealed, so the desktop appeared to
    /// work. On two, the first eligible window is whatever is displayed on the other
    /// display, and that is precisely the window the whole exercise is meant to keep
    /// the foreground away from. Reported as: switching to an empty workspace on one
    /// monitor, launching an application, and finding it on the other monitor's
    /// workspace. Measured, cross-process, with the desktop losing every time.
    /// </para>
    /// <para>
    /// So the foreground is given to a window of Shubbak's own instead - see
    /// <see cref="FocusSink"/> - placed on the monitor whose workspace is empty. That
    /// makes it the window Windows hands the foreground back to when the launcher
    /// closes, and also when the last window on the workspace closes, hides or
    /// minimises after having taken the foreground from it. The desktop remains
    /// available by configuration for anyone who would rather Shubbak owned no such
    /// window, and as the fallback should the sink refuse to take the foreground.
    /// </para>
    /// <para>
    /// Still narrow where narrowness earns something. A window Shubbak does not manage
    /// and that is not the shell - a dialog, a launcher still open, an elevated Task
    /// Manager - is left alone, which is what keeps something the user is actually
    /// working in out of it. The shell itself is not exempt: the desktop holding the
    /// foreground is where an earlier release left it, or where a fresh logon did, and
    /// is exactly the state in which a launcher closing goes to the other monitor.
    /// </para>
    /// </remarks>
    private void ReleaseStaleForeground()
    {
        nint foreground = Win32Window.GetForeground();

        bool sinkHasIt = _sink.Is(foreground);
        bool held = !sinkHasIt && _windows.TryGet(foreground, out WindowNode? stale) && IsStaleForeground(stale, _wm.FocusedWindow);
        bool unclaimed = foreground == 0 || WindowFilter.IsShellWindow(foreground);

        if (!sinkHasIt && !held && !unclaimed) return;

        // Not while suspended: a redraw asked for then still lays out, but suspended
        // means out of the way, and the sink was hidden on the way in for that reason.
        //
        // Asked even when the sink already has the foreground, because the monitor may
        // have changed under it: the last window on the other display closing hands
        // the foreground back to a sink still sitting on the previous empty workspace's
        // monitor, and a launcher that opens on the foreground window's monitor would
        // open there. Take moves it and does nothing else in that case.
        if (_config.EmptyWorkspaceFocus == EmptyWorkspaceFocus.Hold && !_suspended &&
            _wm.FocusedMonitor is { } monitor &&
            _sink.Take(monitor.WorkArea))
        {
            if (!sinkHasIt && Log.IsEnabled(LogLevel.Debug))
            {
                Log.Debug(LogCategory.Window,
                    $"foreground taken from {(held ? $"unfocused 0x{foreground:X}" : "the shell")} by the focus sink on {monitor.DeviceId}");
            }

            return;
        }

        // Nothing of Shubbak's has it and nothing of Shubbak's is to take it: the
        // desktop holding the foreground is the resting state of this mode.
        if (!held) return;

        if (WindowActions.FocusDesktop() && Log.IsEnabled(LogLevel.Debug))
        {
            Log.Debug(LogCategory.Window,
                $"foreground released from unfocused 0x{foreground:X} to the desktop");
        }
    }

    /// <summary>
    /// Makes the window agree with the tree about being minimised.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The tree's minimised state used to be notional. Nothing ever called
    /// <c>ShowWindow</c>, and the only thing that realised it was the layout pass
    /// concealing the window - so <c>toggle-minimized</c> produced a window that was
    /// cloaked but not minimised: absent from the screen, absent from the taskbar's
    /// idea of minimised, and restorable only by whatever could see through a cloak.
    /// </para>
    /// <para>
    /// Written as a reconciliation rather than an action so that it works from both
    /// directions. When Windows minimised the window and told us, the two already
    /// agree and nothing happens. When a command changed the tree, they disagree and
    /// the window is brought into line. One rule, no need to know which side started
    /// it, and no way for a command and an event to fight.
    /// </para>
    /// </remarks>
    private static void ReconcileMinimised(WindowNode window)
    {
        nint handle = (nint)window.Handle;
        if (handle == 0 || !Win32Window.Exists(handle)) return;

        bool wanted = window.State == WindowState.Minimised;
        if (wanted == Win32Window.IsMinimised(handle)) return;

        if (wanted) WindowActions.Minimise(handle);
        else WindowActions.Restore(handle);
    }

    /// <summary>
    /// Whether a periodic job is due, recording that it ran when it is.
    /// </summary>
    /// <remarks>
    /// The tick carries three jobs on their own timers - monitors, the focus border,
    /// the session - and each had written out this arithmetic for itself. Converting
    /// Stopwatch ticks to milliseconds in three places is three chances to get the
    /// conversion the wrong way round, and the symptom would be a job that silently
    /// never runs or one that runs every pass.
    /// </remarks>
    /// <param name="intervalMs">The shortest gap between runs.</param>
    /// <param name="now">The current timestamp, shared by every job on this tick.</param>
    /// <param name="last">
    /// When the job last ran, updated in place. Zero means it never has, which is
    /// always due - the first pass should not have to wait out an interval.
    /// </param>
    private static bool DueEvery(double intervalMs, long now, ref long last)
    {
        if (last != 0 && (now - last) * 1000.0 / Stopwatch.Frequency < intervalMs) return false;

        last = now;
        return true;
    }

    /// <summary>Identifies each entry in the tray menu.</summary>
    /// <remarks>
    /// Explicit values because they cross into Win32 as menu command ids and back, and
    /// an id that shifts because an entry was inserted above it is the kind of bug that
    /// makes the wrong menu item run.
    /// </remarks>
    private static class TrayCommand
    {
        public const int ToggleSuspend = 1;
        public const int TogglePause = 2;
        public const int ReloadConfig = 3;
        public const int OpenConfigFolder = 4;
        public const int Exit = 5;
    }

    /// <summary>
    /// Puts an icon beside the clock.
    /// </summary>
    /// <remarks>
    /// Best effort. A window manager without a tray icon is a window manager; refusing
    /// to start because the shell was not ready yet would be a poor trade, and the
    /// shell frequently is not ready at logon, which is precisely when this runs.
    /// </remarks>
    private void StartTray()
    {
        _tray.MenuItems = BuildTrayMenu;
        _tray.ItemChosen = OnTrayCommand;
        _tray.SessionEnding = OnSessionEnding;
        _tray.CloseRequested = () =>
        {
            Log.Info(LogCategory.Wm, "asked to close; leaving");
            Stop();
        };

        if (_tray.Create(TrayTooltip()))
        {
            // Worth a line. The tray is the one way in that does not need the keyboard,
            // so whether it is there is exactly what somebody wants to know when the
            // keyboard is the thing that has stopped working.
            Log.Info(LogCategory.Wm, "tray icon added");
            return;
        }

        Log.Warn(LogCategory.Wm, "no tray icon this session");
    }

    /// <summary>
    /// Describes the current state in the menu, rather than listing fixed labels.
    /// </summary>
    /// <remarks>
    /// Built each time it is opened. The difference between "Suspend" and "Resume" is
    /// the whole reason somebody opens it, and a menu that says the wrong one is worse
    /// than no menu at all.
    /// </remarks>
    private IReadOnlyList<TrayMenuItem> BuildTrayMenu() =>
    [
        _suspended
            ? new TrayMenuItem(TrayCommand.ToggleSuspend, "Resume\tkeyboard released", Default: true)
            : new TrayMenuItem(TrayCommand.ToggleSuspend, "Suspend - release the keyboard"),

        new TrayMenuItem(TrayCommand.TogglePause, "Stop arranging windows", Checked: _wm.IsPaused),

        TrayMenuItem.Separator,

        new TrayMenuItem(TrayCommand.ReloadConfig, "Reload configuration"),
        new TrayMenuItem(TrayCommand.OpenConfigFolder, "Open configuration folder"),

        TrayMenuItem.Separator,

        new TrayMenuItem(TrayCommand.Exit, "Exit Shubbak"),
    ];

    /// <summary>Runs whatever was chosen from the tray menu.</summary>
    /// <remarks>
    /// Routed through the same commands a keybinding runs, rather than calling the
    /// methods directly. A tray that could reach states the keyboard could not would
    /// be a second way for the program to behave, and this codebase has one executor
    /// precisely so that cannot happen.
    /// </remarks>
    private void OnTrayCommand(int id)
    {
        switch (id)
        {
            case TrayCommand.ToggleSuspend:
                RunCommand(new ToggleSuspendCommand());
                break;

            case TrayCommand.TogglePause:
                RunCommand(new TogglePauseCommand());
                break;

            case TrayCommand.ReloadConfig:
                RunCommand(new ReloadConfigCommand());
                break;

            case TrayCommand.OpenConfigFolder:
                OpenConfigFolder();
                break;

            case TrayCommand.Exit:
                // Everything, not just the window manager. The item says "Exit
                // Shubbak", and somebody clicking it with a mouse is done with the
                // program - not restarting it, which is the case wm-exit exists for.
                // A palette and a watcher left waiting after that were the only sign
                // the two were ever different.
                RunCommand(new ExitAllCommand());
                break;

            default:
                break;
        }

        _tray.SetTooltip(TrayTooltip());
    }

    /// <summary>
    /// Tells a first-time user what just happened and what to press.
    /// </summary>
    /// <remarks>
    /// The notification is the whole of the onboarding for somebody who started the
    /// window manager without a terminal - the Start Menu shortcut, the installer's
    /// checkbox, a double-click. It names the file so they know what to edit, and one
    /// key: the palette, whose <c>?</c> lists every other key. Short, because the
    /// shell truncates it at 256 characters and because a toast is not a manual.
    /// </remarks>
    private void AnnounceFirstRun()
    {
        string where = _configPath is { Length: > 0 } path ? path : "your config folder";

        _tray.ShowNotification(
            "Shubbak is running",
            $"A starter config was written to {where}. " +
            "alt+shift+space opens the palette; type ? there for every key. " +
            "alt+shift+e exits.");
    }

    /// <summary>Shows the folder the config was loaded from.</summary>
    /// <remarks>
    /// <para>
    /// The directory rather than the file, because the answer to "where do I change
    /// this" is a place, and because a user with no config yet still needs to be shown
    /// where to put one - so with no config the folder shown is the one
    /// <c>shubbak config init</c> would write to, created if need be, which is exactly
    /// the moment this menu item is most likely to be clicked.
    /// </para>
    /// <para>
    /// Opened with the shell directly rather than through <see cref="ShellExecute"/>,
    /// which splits its argument as a command line: a profile path with a space in it
    /// - <c>C:\Users\John Smith\...</c> - was cut at the space and opened the wrong
    /// thing, or nothing.
    /// </para>
    /// </remarks>
    private void OpenConfigFolder()
    {
        string? folder = _configPath is { Length: > 0 } path
            ? Path.GetDirectoryName(Path.GetFullPath(path))
            : Path.GetDirectoryName(ConfigPathResolver.Resolve(null).Path ?? ConfigPathResolver.DefaultWriteLocation());

        if (folder is not { Length: > 0 })
        {
            Log.Warn(LogCategory.Config, "there is no configuration folder to open");
            return;
        }

        try
        {
            Directory.CreateDirectory(folder);

            using var explorer = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Error(LogCategory.Config, $"could not open the configuration folder {folder}", ex);
        }
    }

    /// <summary>What hovering over the icon says.</summary>
    private string TrayTooltip()
    {
        if (_suspended) return "Shubbak - suspended, keyboard released";
        if (_wm.IsPaused) return "Shubbak - not arranging windows";

        IReadOnlyList<string> active = _contexts.ActiveNames();

        return active.Count > 0
            ? $"Shubbak {ShubbakVersion.Current} - {string.Join(", ", active)}"
            : $"Shubbak {ShubbakVersion.Current}";
    }

    /// <summary>
    /// Lets go of the keyboard and the desktop, keeping everything else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The two hooks are removed and the windows are left exactly where they are. The
    /// tree, the workspaces, which windows are concealed and which are not - all of it
    /// stays in memory, so resuming is instant and nothing on screen moves in either
    /// direction.
    /// </para>
    /// <para>
    /// This is what exiting was being used for, and it is better at it. A clean exit
    /// un-conceals every window on every workspace on the way out, which is right for
    /// exiting - nothing should be stranded if Shubbak does not come back - and quite
    /// wrong as a thing that happens every time somebody starts a game. Coming back
    /// then costs a fresh start: measured at over two seconds, plus re-adopting every
    /// window, plus the bar and the palette restarting with it.
    /// </para>
    /// </remarks>
    private void Suspend()
    {
        if (_suspended) return;

        _suspended = true;

        // The keyboard first. It is the one the user is waiting on, and the reason
        // they asked.
        _keyboard?.Dispose();
        _keyboard = null;

        _winEvents?.Dispose();
        _winEvents = null;

        // For the same reason as pausing: nothing is watching the desktop, so nothing
        // of Shubbak's should be eligible to be handed the keyboard.
        _sink.Retire();

        // Anything half-observed belongs to a world we are no longer watching.
        _settling.Clear();
        _layoutDirty = false;

        string how = RegisterResumeHotKey();

        Log.Info(LogCategory.Wm, $"suspended: keyboard hook and window events released; {how}");

        Publish(new WmResult(true, [new SuspendChanged(true)]));
        _tray.SetTooltip(TrayTooltip());
    }

    /// <summary>Takes the keyboard and the desktop back.</summary>
    /// <remarks>
    /// Windows that appeared while suspended were never seen, so the desktop is
    /// re-read rather than assumed unchanged. Everything already in the tree keeps its
    /// workspace, which is what makes this cheap.
    /// </remarks>
    private void Resume()
    {
        if (!_suspended) return;

        _suspended = false;
        _resumeHotKey.Unregister();

        _winEvents = new WinEventSource { WorkQueued = _loop.Wake };
        _winEvents.Start();

        _keyboard = new KeyboardSource { WorkQueued = _loop.Wake };
        _keyboard.Start(_bindings.Capture);

        // Whatever opened, closed or moved while nobody was looking.
        SyncMonitors();
        ReconcileWindowsAfterResume();

        // The contexts were frozen with the hooks, and the windows their conditions watch
        // may have come or gone. Re-read, and let the next tick decide.
        SeedContextFacts();

        _layoutDirty = true;

        Log.Info(LogCategory.Wm, $"resumed: {_windows.ManagedCount} windows managed");

        Publish(new WmResult(true, [new SuspendChanged(false)]));
        _tray.SetTooltip(TrayTooltip());
    }

    /// <summary>Reconciles the desktop against the live tree after hooks were off.</summary>
    private void ReconcileWindowsAfterResume()
    {
        // The disk session describes an earlier run, not this suspended one. Replaying
        // it skipped already-managed windows before claiming their entries, allowing
        // a hidden Teams helper to take the real window's saved Chat placement.
        ReleaseDepartedWindows();

        foreach (nint handle in _windows.HandlesSnapshot())
        {
            if (!_windows.TryGet(handle, out WindowNode? window)) continue;

            string title = Win32Window.GetTitle(handle);
            if (!string.Equals(title, window.Identity.Title, StringComparison.Ordinal))
            {
                Publish(_wm.UpdateTitle(window, title));
                if (_rules.HasRulesFor(RuleTrigger.OnTitleChange))
                    ApplyRules(window, ToAttributes(handle), RuleTrigger.OnTitleChange);
                if (!_windows.IsManaged(handle)) continue;
            }

            // Our inactive workspaces and scratchpads remain ours. In particular,
            // minimisation used as a concealment method is not a user state change.
            if (_committer.IsConcealing(handle)) continue;

            if (Win32Window.IsMinimised(handle))
            {
                if (window.State != WindowState.Minimised)
                    Publish(_wm.SetWindowState(window, WindowState.Minimised));
            }
            else
            {
                if (window.State == WindowState.Minimised) Publish(_wm.RestoreFromAway(window));
                if (window.State == WindowState.Floating && !Win32Window.IsMaximised(handle) &&
                    (window.Monitor is not { } monitor ||
                     !NativeFullscreen.CoversMonitor(Win32Window.GetBounds(handle), monitor.Bounds)))
                {
                    Rect bounds = WindowCommitter.VisibleBounds(handle);
                    if (!bounds.IsEmpty) window.FloatingRect = bounds;
                }
            }

            // Positions can change while we are not watching. Preserve a floating
            // window's new rectangle; let the next layout reassert a tile's target.
            _committer.Forget(handle);
            _maximiseGrace.Remove(handle);
        }

        // Observe native maximise/fullscreen changes before a layout can overwrite
        // them. Their oversized rectangles must not replace a floating restore rect.
        _ = DetectNativeFullscreen();

        IReadOnlyList<nint> existing = Win32Window.EnumerateTopLevel();
        _windows.ForgetMissingVerdicts(new HashSet<nint>(existing));

        foreach (nint handle in existing)
        {
            // A tray window may have shown itself while the show hook was absent.
            // Its temporary startup verdict expires; an explicit exclusion does not.
            if (!WindowCommitter.IsConcealed(handle)) _windows.NoLongerSetAside(handle);
            TryManage(handle);
        }

        // Follow where the user actually left the keyboard, rather than an old
        // saved monitor view or whichever new window enumeration happened to end on.
        nint foreground = Win32Window.GetForeground();
        if (_windows.IsManaged(foreground) &&
            !WindowCommitter.IsConcealed(foreground) && !Win32Window.IsMinimised(foreground))
            HandleWindowEvent(new WinEventNotification(WinEventKind.Foreground, foreground));
    }

    /// <summary>Forgets departures missed while the window hooks were absent.</summary>
    private void ReleaseDepartedWindows()
    {
        foreach (nint handle in _windows.HandlesSnapshot())
        {
            if (!_windows.TryGet(handle, out WindowNode? window)) continue;

            if (!Win32Window.Exists(handle) ||
                Win32Window.GetProcessId(handle) != (uint)window.Identity.ProcessId ||
                !string.Equals(Win32Window.GetClassName(handle), window.Identity.ClassName, StringComparison.Ordinal))
            {
                TryUnmanage(handle, windowGone: true);
                continue;
            }

            if (!_committer.IsConcealing(handle) && !Win32Window.IsMinimised(handle) &&
                WindowCommitter.IsConcealed(handle))
            {
                TryUnmanage(handle);
                _windows.SetAside(handle);
            }
        }
    }

    /// <summary>
    /// Asks the system to watch for the chord that resumes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Taken from the user's own configuration rather than invented or made into
    /// another setting: whichever key is bound to <c>wm-toggle-suspend</c> or
    /// <c>wm-resume</c> is the one they will press, because it is the one that got them
    /// here. A toggle whose key stops working the moment it is used would be a strange
    /// kind of toggle.
    /// </para>
    /// <para>
    /// Failure is survivable and reported rather than fatal. Another program may
    /// already own the chord - <c>RegisterHotKey</c> refuses rather than sharing - and
    /// <c>shubbak wm-resume</c> still works regardless.
    /// </para>
    /// </remarks>
    private string RegisterResumeHotKey()
    {
        if (FindResumeBinding() is not { } binding)
        {
            return "no key is bound to wm-toggle-suspend or wm-resume, so resume with " +
                   "`shubbak wm-resume`";
        }

        if (!ResumeHotKey.Supports((KeyModifiers)binding.Key.Modifiers))
            return "Windows cannot register a sided/AltGr resume chord; add a generic wm-resume binding, or use `shubbak wm-resume`";

        bool ok = _resumeHotKey.Register(
            (KeyModifiers)binding.Key.Modifiers, binding.Key.VirtualKey, binding.Key.Display);

        return ok
            ? $"press {binding.Key.Display} to resume"
            : $"{binding.Key.Display} is already taken by another program, so resume with " +
              "`shubbak wm-resume`";
    }

    /// <summary>The binding that will be used to come back, if there is one.</summary>
    private Keybinding? FindResumeBinding()
    {
        Keybinding? unsupported = null;
        foreach (Keybinding binding in _config.Keybindings)
        {
            if (!binding.Commands.Any(command => command is ToggleSuspendCommand or ResumeCommand)) continue;
            if (ResumeHotKey.Supports((KeyModifiers)binding.Key.Modifiers)) return binding;
            unsupported ??= binding;
        }
        return unsupported;
    }

    /// <summary>
    /// Notices the resume chord, which arrives as a thread message.
    /// </summary>
    /// <remarks>
    /// A hotkey registered against a thread rather than a window produces a
    /// <c>WM_HOTKEY</c> with no window to dispatch to, so the pump reports it here
    /// instead of discarding it.
    /// </remarks>
    private void OnLoopMessage(uint message, nuint wParam, nint lParam)
    {
        // Explorer restarting takes every tray icon with it, and tells each program so
        // it can put its own back. Broadcast to top-level windows rather than posted to
        // ours, so it is seen here rather than in the tray's own window procedure.
        _tray.OnLoopMessage(message);

        if (message != ResumeHotKey.Message || (int)wParam != ResumeHotKey.Id) return;

        Log.Info(LogCategory.Wm, "resume requested from the keyboard");
        Resume();
    }

    /// <summary>
    /// Watches a new placement for a moment, in case the application restores its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Shubbak places a window the moment it adopts it. An application that restores
    /// its own remembered geometry does so shortly afterwards - Firefox reopening onto
    /// the display it was last on is the case this was written for - and Windows
    /// announces that only through <c>EVENT_OBJECT_LOCATIONCHANGE</c>, which is not
    /// subscribed to. See the note in <c>WinEventSource</c> for why not.
    /// </para>
    /// <para>
    /// So the window is looked at, twice, and then left alone. Twice because an
    /// application's startup is not on a schedule anyone knows: the first check catches
    /// the common case and the second covers a slower start. Then it stops, and that
    /// bound is the point - an unbounded watch is how this turns into a window manager
    /// arguing with an application over where a window lives, several times a second,
    /// for as long as both are running.
    /// </para>
    /// <para>
    /// <see cref="WindowCommitter"/> is what actually repairs it; this only decides
    /// that a repair is worth attempting and makes the next pass reconsider a window it
    /// would otherwise skip.
    /// </para>
    /// </remarks>
    private void WatchForDrift(nint handle)
    {
        if (handle == 0) return;

        _settling[handle] = (Stopwatch.GetTimestamp(), 0);
    }

    /// <summary>The moments after placement at which the window is re-examined.</summary>
    /// <remarks>
    /// The first is late enough that an application has shown its window and had a
    /// chance to reposition it, and early enough that a user watching the screen reads
    /// the correction as part of the window opening rather than as the window moving on
    /// its own afterwards. The second is for applications that take longer to settle.
    /// </remarks>
    private static readonly double[] s_settleChecksMs = [300, 900];

    /// <summary>
    /// How often the desktop is checked for a window that has taken itself
    /// full-screen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the <i>leaving</i> case needs this. Entering is caught exactly, by the
    /// check at the top of every layout pass, because entering only matters when a
    /// layout is about to move the window - and that is the one moment the check is
    /// guaranteed to have just run. Leaving has no such moment: an application
    /// restores its own frame and nothing else happens, so without a poll the window
    /// sits at whatever size it restored to until something unrelated triggers a
    /// pass. That was the reported symptom, and the reason it healed when a different
    /// window was moved onto the workspace: that changes the target rectangle, which
    /// is the one thing the committer's skip check cannot ignore.
    /// </para>
    /// <para>
    /// Deliberately shorter than <see cref="IdleInterval"/>, and that is the whole
    /// choice. This adds no wake-ups: it is a due-check riding a tick the loop was
    /// going to take anyway, like the monitor sync and the border refresh beside it.
    /// So the real question is not how often to poll but whether the check survives
    /// the tick it is offered - and an interval equal to the idle wait does not. The
    /// wait is <i>at least</i> a quarter of a second, so it usually passes, but any
    /// event that wakes the pump early restarts the wait and the check misses that
    /// tick entirely, putting the worst case at two idle intervals rather than one.
    /// Two hundred clears it every time, which is why the border refresh beside it
    /// uses the same figure against the same tick.
    /// </para>
    /// <para>
    /// Each pass is one <c>GetWindowRect</c> per window on a displayed workspace,
    /// measured at eight nanoseconds apiece - a tenth of a microsecond for a
    /// workspace-full of windows, against a frame of nearly seventeen thousand - and
    /// none at all while suspended, paused, or animating.
    /// </para>
    /// </remarks>
    private const double NativeFullscreenPollMs = 200;

    /// <summary>When the tree last changed each window's maximised state; see <see cref="NativeMaximise"/>.</summary>
    private readonly Dictionary<nint, long> _maximiseGrace = [];

    private bool InMaximiseGrace(nint handle, long now) =>
        _maximiseGrace.TryGetValue(handle, out long since) && Stopwatch.GetElapsedTime(since, now) < NativeMaximise.Grace;

    /// <summary>When each window a rule said <c>no-focus</c> to arrived; see <see cref="NoFocusArrival"/>.</summary>
    private readonly Dictionary<nint, long> _noFocusArrivals = [];

    /// <summary>
    /// Whether a foreground event for this window is the self-activation of an
    /// arrival under <c>no-focus</c>, to be put back rather than followed.
    /// </summary>
    /// <remarks>
    /// The record is dropped the first time the answer is no - the grace has lapsed,
    /// or the user clicked the window - since from then on its foreground events are
    /// anybody's and there is nothing left to judge.
    /// </remarks>
    private bool IsOwnActivationOfANoFocusArrival(nint handle)
    {
        if (!_noFocusArrivals.TryGetValue(handle, out long arrived)) return false;

        bool own = NoFocusArrival.IsOwnActivation(Stopwatch.GetElapsedTime(arrived), Win32Window.IsAMouseButtonDown());

        if (!own) _noFocusArrivals.Remove(handle);

        return own;
    }

    /// <summary>
    /// Asserts the tree's focus over a window that took the foreground on its own.
    /// </summary>
    /// <remarks>
    /// Nothing when the tree has come to agree with the system in the meantime - a
    /// <c>focus</c> command can have chosen the arrival by now - or when the window
    /// the tree names is not one a pass would raise either.
    /// </remarks>
    private void PutFocusBackAfter(nint arrival)
    {
        WindowNode? keeper = _wm.FocusedWindow;

        if (!HasSomethingToRaise(keeper) || (nint)keeper.Handle == arrival || !keeper.IsOnADisplayedWorkspace)
            return;

        WindowActions.Focus((nint)keeper.Handle);

        if (Log.IsEnabled(LogLevel.Debug))
            Log.Debug(LogCategory.Window, $"no-focus: 0x{arrival:X} took the foreground itself; put back on 0x{keeper.Handle:X}");
    }

    private long _lastNativeFullscreenTicks;

    /// <summary>
    /// Notices a window the application has taken full-screen, and one that has
    /// stopped being.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The replacement for the <c>EVENT_OBJECT_LOCATIONCHANGE</c> subscription that
    /// <see cref="WinEventSource"/> explains at length is not worth its cost here. It
    /// is the same trade the drift watch and the monitor sync already make: notice by
    /// looking, on a timer, instead of by being told, at whatever rate the desktop
    /// feels like telling.
    /// </para>
    /// <para>
    /// Asked only of tiled and floating windows. A window Shubbak has itself put on
    /// the whole monitor answers yes to the same question, so it is never asked - see
    /// <see cref="NativeFullscreen"/>.
    /// </para>
    /// </remarks>
    /// <returns>Whether any window changed, and so whether a pass is owed.</returns>
    private bool DetectNativeFullscreen()
    {
        if (_wm.IsPaused) return false;

        bool changed = false;

        long now = Stopwatch.GetTimestamp();

        foreach ((nint handle, WindowNode window) in _windows)
        {
            // Only what Shubbak has not itself placed on the monitor. Fullscreen and
            // monitor-fullscreen windows match the geometric test by construction, and
            // minimised ones have no rectangle worth reading. Maximised is looked at
            // for one thing only: whether it still is.
            if (window.State is not (WindowState.Tiling or WindowState.Floating or WindowState.Maximised)) continue;

            // Off screen, so its rectangle says nothing about what the user can see -
            // and a concealed window is parked deliberately.
            if (!window.IsOnADisplayedWorkspace) continue;
            if (window.Monitor is not { } monitor) continue;

            // Mid-flight. The animation owns the rectangle until it lands, and while a
            // window is travelling to or from the monitor's edge it will pass through
            // every answer this asks for.
            if (_animation.TryGetCurrent(window.Handle, out _)) continue;

            // Posted and not yet arrived. The rectangle Windows reports is the one the
            // window is leaving, and a window leaving the whole monitor for a tile
            // reads from here as having taken itself full-screen.
            if (_committer.IsInTransit(handle)) continue;

            // The maximise flag, read once here for both questions below. A style read,
            // beside the GetBounds this loop already pays for.
            bool zoomed = Win32Window.IsMaximised(handle);

            // Win+Up, Win+Down, the title-bar buttons: the desktop's maximise and the
            // tree's agree, or the tree gives way. See NativeMaximise for the rule and
            // for why a change the tree made itself is not second-guessed at once.
            switch (NativeMaximise.Decide(window.State, zoomed, InMaximiseGrace(handle, now)))
            {
                case MaximiseTransition.Enter:
                    _maximiseGrace[handle] = now;
                    _committer.Forget(handle);
                    Publish(_wm.SetWindowState(window, WindowState.Maximised));
                    Log.Debug(LogCategory.Layout, $"0x{handle:X} was maximised; the tree follows");
                    changed = true;
                    continue;

                case MaximiseTransition.Leave:
                    _maximiseGrace[handle] = now;
                    _committer.Forget(handle);
                    Publish(_wm.RestoreFromAway(window));
                    Log.Debug(LogCategory.Layout, $"0x{handle:X} was un-maximised; putting it back where it was");
                    changed = true;
                    continue;
            }

            if (window.State == WindowState.Maximised) continue;

            bool covers = NativeFullscreen.CoversMonitor(
                Win32Window.GetBounds(handle), monitor.Bounds);

            // A maximised window is not a full-screen one, however much it looks like
            // one from here. The compositor draws it deliberately oversized - the
            // frame is put off the edge of the screen, which on this desktop is eleven
            // pixels a side - so it overhangs the work area, and on a display with an
            // auto-hiding taskbar and nothing docked at the top the work area is the
            // whole panel. The rectangle then covers the monitor exactly and the
            // geometric test alone says full-screen.
            if (covers && zoomed) covers = false;

            if (covers == window.IsNativeFullscreen) continue;

            // A floating window is given back the position the user chose, so it has
            // to have one recorded before the monitor is handed to it. Tiled windows
            // keep their slot in the tree and need nothing.
            if (covers && window.State == WindowState.Floating)
                window.FloatingRect ??= window.Rect;

            window.IsNativeFullscreen = covers;

            // Both transitions, and for two reasons at once.
            //
            // The cached target has to go, or the committer skips the window as
            // already where it was put - the placement is new, but Forget is what
            // makes the *next* pass act rather than this one, exactly as the drift
            // watch uses it.
            //
            // The cached shadow margins have to go as well, and that is the less
            // obvious half. A window that has gone full-screen has dropped its frame,
            // so its shadow really is nothing; one that has come back really has a
            // shadow again. Keeping the old measurement means every rectangle is
            // expanded or shrunk by a frame that is not there, which is about eight
            // pixels - just enough to clear the animation engine's negligible-distance
            // threshold, so the window would twitch by the width of its own missing
            // shadow on every focus change.
            _committer.Forget(handle);

            changed = true;

            Log.Debug(
                LogCategory.Layout,
                covers
                    ? $"0x{handle:X} took itself full-screen; leaving it the monitor"
                    : $"0x{handle:X} left full-screen; putting it back in its tile");

            // Said out loud, after the flag is set so the payload carries the new
            // answer. Inert for geometry - this method's return value is what owes the
            // pass - so publishing from inside a layout pass, which is one of the two
            // places this runs, does not set the flag that pass is about to clear.
            Publish(new WmResult(true, [new WindowNativeFullscreenChanged(window, covers)]));
        }

        return changed;
    }

    /// <summary>Re-reads the desktop for full-screen changes on a timer.</summary>
    /// <remarks>
    /// Never while anything is moving. A window travelling to or from the edge of the
    /// display passes through every answer this asks for, and the rectangle belongs to
    /// the animation until it lands.
    /// </remarks>
    private void MaybeDetectNativeFullscreen(long now)
    {
        // Before the due-check, not after, and the order is the point. A motion is
        // driven at frame rate, so an interval expiring in the middle of one would
        // otherwise consume the slot and do nothing - stamping the timer on the way
        // past and pushing the first real look a whole interval further out. Which is
        // exactly the common path: a focus change lays out, the layout starts a
        // motion, and the window the user is about to take out of full-screen is on
        // the other side of it. Asked first, the check simply waits, and runs on the
        // first tick after the desktop is still again.
        if (_animation.IsAnimating) return;

        if (!DueEvery(NativeFullscreenPollMs, now, ref _lastNativeFullscreenTicks)) return;

        if (DetectNativeFullscreen()) _layoutDirty = true;
    }

    /// <summary>
    /// Re-places arrivals that moved themselves and tiles that grew back over a neighbour.
    /// </summary>
    private void SettleArrivedWindows(long now)
    {
        if (_settling.Count == 0) return;

        _settleScratch.Clear();

        foreach ((nint handle, (long placed, int attempt)) in _settling)
        {
            double elapsedMs = (now - placed) * 1000.0 / Stopwatch.Frequency;

            if (elapsedMs < s_settleChecksMs[attempt]) continue;

            _settleScratch.Add(handle);
        }

        foreach (nint handle in _settleScratch)
        {
            (long placed, int attempt) = _settling[handle];

            if (!_windows.TryGet(handle, out WindowNode? window))
            {
                _settling.Remove(handle);
                continue;
            }

            // Only while the placement is ours to enforce. In particular an edge
            // being dragged over a neighbour is a resize, not a failed placement.
            if (!Win32Window.Exists(handle) || !window.IsOnADisplayedWorkspace ||
                WindowNode.IsAway(window.State) || window.IsNativeFullscreen || _dragOrigin.ContainsKey(handle))
            {
                _settling.Remove(handle);
                continue;
            }

            // Mid-flight, or posted and not yet arrived. Either way the window's
            // position is not its own to be judged on: the animation owns it until it
            // lands, and a placement the window has not processed yet makes it report
            // where it used to be - which measured against its destination always
            // reads as displacement, and was. Left for a later tick, with the attempt
            // kept, so the look happens once the window is still. Both waits are
            // bounded - by the motion's duration and by the committer's grace - so the
            // watch still ends.
            if (_animation.TryGetCurrent(window.Handle, out _) || _committer.IsInTransit(handle)) continue;

            // Done watching. Recorded before the check so that every path through the
            // rest of this loop is the last one for this window at this attempt, and
            // the bound holds however the check turns out.
            if (attempt + 1 >= s_settleChecksMs.Length) _settling.Remove(handle);
            else _settling[handle] = (placed, attempt + 1);

            Rect actual = WindowCommitter.VisibleBounds(handle);
            if (!PlacementDrift.HasEscaped(actual, window.Rect, window.Monitor?.Bounds) &&
                !(window.IsTiled && PlacementDrift.OverflowsTile(actual, window.Rect)))
            {
                continue;
            }

            Log.Debug(
                LogCategory.Layout,
                $"0x{handle:X} settled at {actual}; putting it back at {window.Rect}");

            // Forgetting the cached rectangle is what makes the next pass act. Without
            // it the placement is unchanged, so the committer skips the window as
            // already done - which is the whole reason this was invisible.
            _committer.Forget(handle);
            _layoutDirty = true;
        }
    }

    /// <summary>
    /// Periodically re-reads the monitor layout.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The work area is not static. Taj reserves its strip through the shell's appbar
    /// API, and if the bar starts after the window manager - which it does, since the
    /// window manager launches it - the work area shrinks <i>after</i> the initial
    /// read. Without this, windows are tiled underneath the bar until something else
    /// happens to trigger a relayout.
    /// </para>
    /// <para>
    /// The same path covers everything else that moves the work area: the taskbar
    /// being resized or set to auto-hide, a resolution change, DPI changes, and
    /// monitors being plugged or unplugged.
    /// </para>
    /// <para>
    /// Polled rather than driven by <c>WM_SETTINGCHANGE</c> because the daemon has no
    /// window to receive it, and enumerating a handful of monitors twice a second is
    /// far cheaper than creating and pumping one just for this.
    /// </para>
    /// </remarks>
    private void MaybeSyncMonitors(long now)
    {
        if (!DueEvery(2_000, now, ref _lastMonitorSyncTicks)) return;

        // Enumerated once and handed to both, rather than each asking the display
        // configuration for itself. Asking twice a second, forever, for the whole life
        // of the process is the same waste SettleWorkArea already avoids.
        IReadOnlyList<MonitorInfo> monitors = MonitorSource.Enumerate();

        // Re-read here rather than once at startup, because both answers change while
        // the program runs: a monitor is plugged in, a refresh rate is switched, a
        // laptop panel drops to 60 on battery, or the user turns animations off in
        // Accessibility while wondering why this one ignores them.
        RefreshDisplayPreferences(monitors);

        if (MonitorLayoutChanged(monitors)) SyncMonitors(monitors);

        // A destroy event missed - the hooks are down while suspended - would leave a
        // context on for ever. One IsWindow per remembered handle, only while any is
        // remembered, is the price of never being wrong about that.
        if (_contexts.TracksAnyWindow) _contexts.Prune(Win32Window.Exists);
    }

    /// <summary>
    /// Re-reads what the display and the system say about animating.
    /// </summary>
    private void RefreshDisplayPreferences(IReadOnlyList<MonitorInfo> monitors)
    {
        int fastest = 0;

        foreach (MonitorInfo monitor in monitors)
            fastest = Math.Max(fastest, DisplayPreferences.RefreshRateHz(monitor.DeviceId));

        _displayHz = fastest > 0 ? fastest : AnimationOptions.FallbackFps;

        _systemWantsAnimation = DisplayPreferences.SystemWantsAnimation();

        bool remote = DisplayPreferences.IsRemoteSession();

        // Read from the probe rather than asked of the shell here: the shell answers
        // in its own time, and this is the tick thread. Null until the probe has had
        // its first answer, which keeps "not asked yet" meaning exactly that.
        UserActivity? activity = _activityProbe.Current ?? _userActivity;

        // Announced only when either answer moved. The read happens every two seconds
        // for the life of the process; the event happens when a remote session begins
        // or ends, or a presentation starts or stops, which is a handful of times a
        // day. The first read always differs from "not asked yet", so a subscriber
        // connected from the start is told once, and everyone else reads the snapshot.
        bool changed = remote != _isRemoteSession || activity != _userActivity;

        _isRemoteSession = remote;
        _userActivity = activity;

        // Applied before the announcement, so anything that hears the event and asks
        // for the animation state gets the answer the event implies.
        ApplySystemAnimationPreference();

        if (changed) Publish(new WmResult(true, [new EnvironmentChanged(remote, activity ?? UserActivity.Unknown)]));
    }

    /// <summary>
    /// Tells the engine whether the system is willing to have anything animated.
    /// </summary>
    /// <remarks>
    /// Pushed into the engine's own options rather than checked at each call site, so
    /// there is one place that decides and no path that can forget to ask. Anything
    /// already moving is stopped, for the same reason a reload that turns animation off
    /// stops it: leaving in-flight motion running means the setting appears not to have
    /// worked.
    /// </remarks>
    private void ApplySystemAnimationPreference()
    {
        bool wanted = ShouldAnimate;

        if (_animation.Options.Enabled == wanted) return;

        _animation.Options = _animation.Options with { Enabled = wanted };

        if (!wanted) _animation.Clear();

        Log.Info(
            LogCategory.Wm,
            wanted
                ? "animation enabled"
                : $"animation disabled: {(_isRemoteSession ? "remote session" : "the system has animations turned off")}");
    }

    /// <summary>
    /// Whether the user has left animations switched on in Windows.
    /// </summary>
    /// <remarks>
    /// Combined with the configured setting rather than replacing it, because they
    /// answer different questions: the configuration says what this program should do,
    /// and this says what the person using the machine already asked every program to
    /// do. Either one saying no is a no.
    /// </remarks>
    private bool _systemWantsAnimation = true;

    /// <summary>Whether the session is being viewed over a remote connection.</summary>
    private bool _isRemoteSession;

    /// <summary>
    /// What the shell last said the user was doing, or null before the first read.
    /// </summary>
    /// <remarks>
    /// Nullable so that the first read is a change and is announced, and so the state
    /// snapshot can say "not asked yet" rather than inventing an answer.
    /// </remarks>
    private UserActivity? _userActivity;

    /// <summary>The session as the daemon last saw it, for the state snapshot.</summary>
    internal StateProjection.SessionInfo Session => new(_isRemoteSession, _userActivity);

    /// <summary>
    /// Whether motion should be animated at all, taking the system into account.
    /// </summary>
    private bool ShouldAnimate =>
        _config.Animation.Enabled && _systemWantsAnimation && !_isRemoteSession;

    /// <summary>
    /// Whether an already-read monitor list differs from the tree.
    /// </summary>
    /// <remarks>
    /// Checked before syncing because <see cref="SyncMonitors(IReadOnlyList{MonitorInfo})"/>
    /// publishes events and marks the layout dirty, and doing that twice a second
    /// regardless would keep the window manager permanently busy on an idle desktop.
    /// </remarks>
    private bool MonitorLayoutChanged(IReadOnlyList<MonitorInfo> current)
    {
        if (current.Count != _wm.Root.Monitors.Count) return true;

        foreach (MonitorInfo info in current)
        {
            MonitorNode? existing = _wm.Root.FindMonitor(info.DeviceId);

            if (existing is null ||
                existing.Bounds != info.Bounds ||
                existing.WorkArea != info.WorkArea ||
                existing.Dpi != info.Dpi)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Periodically writes the session, so a crash or a power cut does not lose the
    /// arrangement.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Time-based rather than change-based. Saving on every change would write the
    /// file dozens of times while dragging a window, and the arrangement genuinely
    /// worth preserving is the settled one, not every intermediate state.
    /// </para>
    /// <para>
    /// Skipped while windows are animating, so a save never lands mid-transition and
    /// records geometry that was never really the layout.
    /// </para>
    /// </remarks>
    private void MaybeSaveSession(long now)
    {
        if (_animation.IsAnimating) return;
        if (!DueEvery(30_000, now, ref _lastSessionSaveTicks)) return;

        // Empty is a real change too. Retaining the last nonempty session could
        // resurrect a window its application had since dismissed to the tray.
        SessionStore.Save(_wm.Root, _sessionPath, routine: true, focusedMonitor: _wm.FocusedMonitor);
    }

    /// <summary>Drives one frame of in-flight window motion.</summary>
    private void AdvanceAnimation(double deltaMs, double firstFrameMs)
    {
        if (_frameScratch.Length < _animation.ActiveCount)
            _frameScratch = new AnimationFrame[Math.Max(_animation.ActiveCount * 2, 128)];

        int count = _animation.Tick(deltaMs, _frameScratch, firstFrameMs);

        // Counted before the early return, and the batch size recorded even when it is
        // zero. The engine now declines to emit a frame for a window whose rectangle
        // has not changed since the last one - which through the settling tail of an
        // ease-out is most of them - so a tick that commits nothing is the optimisation
        // working, not a frame being missed.
        //
        // Counting it as a miss would have made "frames delivered against due" report a
        // growing deficit the better this got, which is the sort of instrument that
        // sends the next person looking in precisely the wrong direction.
        _framesDelivered++;
        _frameBatchSize.Record(count);

        if (count == 0) return;

        long committing = Stopwatch.GetTimestamp();

        // One posted SetWindowPos per moving window. Not the DeferWindowPos batch the
        // S2 spike was credited with: that API refuses the flags both it and this
        // program used, so the batch never ran anywhere - see WindowCommitter.
        _committer.CommitFrame(_frameScratch.AsSpan(0, count));

        // Timed on its own. ADR 0001 measured 94.6% of frame time inside this call at
        // twenty windows; posted, it should be a tenth of a millisecond per window
        // whatever the targets are doing, and this is what says whether it is.
        _commitFrameDuration.Record(
            (Stopwatch.GetTimestamp() - committing) * 1000.0 / Stopwatch.Frequency);

        // A window that has just stopped moving has almost certainly repainted its own
        // frame on the way, and applications that draw their own frame rewrite the
        // border colour when they do. Re-asserted at the end of the movement rather
        // than at the start of it: the layout pass that began the animation ran a
        // hundred and forty milliseconds ago, and anything it set has since been
        // painted over.
        if (!_config.Effects.Enabled) return;

        for (int i = 0; i < count; i++)
        {
            if (_frameScratch[i].IsFinal) RefreshBorderFor((nint)_frameScratch[i].Handle);
        }
    }

    /// <summary>Re-applies whichever border a window should be wearing.</summary>
    /// <remarks>
    /// Both colours, not just the focused one. A move swaps two windows and resizes
    /// both, so the one that is merely alongside loses its unfocused border just as
    /// readily - and the once-a-second refresh only ever heals the focused window, so
    /// nothing put that one back until focus next moved.
    /// </remarks>
    private void RefreshBorderFor(nint handle)
    {
        if (!_windows.TryGet(handle, out WindowNode? window)) return;

        ApplyBorder(window, ColourFor(window, ReferenceEquals(window, _borderedWindow)));
    }

    /// <summary>Which border colour a window should be wearing.</summary>
    /// <remarks>
    /// <para>
    /// A window that is not in the tiling flow can be given its own colour, because
    /// from the outside it looks identical to one that is - same border, same focus -
    /// while behaving completely differently: it ignores the layout, it can be dragged
    /// anywhere, and directional focus skips over it. Not being able to tell which
    /// kind of window is in front turns every one of those differences into a surprise.
    /// </para>
    /// <para>
    /// Falls back to the ordinary colours when unset, so the setting costs nothing to
    /// anyone who does not want it.
    /// </para>
    /// </remarks>
    private string? ColourFor(WindowNode window, bool focused)
    {
        WindowEffects effects = _config.Effects;

        if (window.IsTiled)
            return focused ? effects.FocusedColour : effects.UnfocusedColour;

        return focused
            ? effects.FloatingColour ?? effects.FocusedColour
            : effects.FloatingUnfocusedColour ?? effects.UnfocusedColour;
    }

    /// <summary>
    /// Marks the focused window with a coloured border.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the two windows whose state changed are touched, not every managed
    /// window. Re-applying a border that is already correct is a compositor round
    /// trip per window per focus change, and with a dozen windows open that is
    /// noticeable.
    /// </para>
    /// <para>
    /// When no unfocused colour is configured, unfocused windows have their border
    /// cleared rather than being given one - a border on everything is visual noise
    /// and defeats the purpose of marking the focused window at all.
    /// </para>
    /// <para>
    /// Geometry changes re-assert it even when focus did not move. The border belongs
    /// to the window, not to Shubbak, and an application that draws its own frame
    /// rewrites it while repainting - which a resize reliably provokes. Skipping the
    /// re-assert because the same window was still focused meant that after every
    /// move the border simply went out, and stayed out until the once-a-second
    /// refresh happened to come round. That refresh is phase-locked to startup, so
    /// the gap was anywhere up to a full second.
    /// </para>
    /// </remarks>
    /// <param name="geometryChanged">
    /// True when windows have just been placed, so borders may have been repainted
    /// away even though focus is unchanged.
    /// </param>
    private void ApplyFocusBorder(bool geometryChanged = false)
    {
        if (!_config.Effects.Enabled) return;

        WindowNode? focused = _wm.FocusedWindow;

        if (ReferenceEquals(focused, _borderedWindow))
        {
            // Same window, but it may have just been resized out of its border.
            if (geometryChanged && focused is not null)
                ApplyBorder(focused, ColourFor(focused, focused: true));

            return;
        }

        if (_borderedWindow is { } previous && Win32Window.Exists((nint)previous.Handle))
            ApplyBorder(previous, ColourFor(previous, focused: false));

        if (focused is not null) ApplyBorder(focused, ColourFor(focused, focused: true));

        _borderedWindow = focused;
    }

    /// <summary>
    /// Reasserts the focused window's border.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>DWMWA_BORDER_COLOR</c> is a property of the window, not of Shubbak, and
    /// applications are free to set it themselves. Ones that manage their own frame -
    /// Windows Terminal and other WinUI applications especially - reset it as part of
    /// ordinary repainting, which silently clears ours.
    /// </para>
    /// <para>
    /// Setting it once when focus changes is therefore not enough: the border would
    /// vanish partway through using a window and not return until focus moved away
    /// and back. Reasserting on a timer makes it heal itself no matter what the
    /// application does.
    /// </para>
    /// <para>
    /// A fifth of a second rather than a whole one. Deactivating such a window makes
    /// it repaint, so opening any transient thing over it - a launcher, a command
    /// palette - cleared the border and left it cleared for up to a second, which
    /// reads as the border flickering every time. The cost is one compositor call on
    /// one window five times a second, which is not a cost.
    /// </para>
    /// </remarks>
    private void MaybeRefreshFocusBorder(long now)
    {
        if (!_config.Effects.Enabled) return;
        if (!DueEvery(200, now, ref _lastBorderRefreshTicks)) return;

        ReassertFocusBorder();
    }

    /// <summary>
    /// Puts the focused window's border back, whatever the window did to it.
    /// </summary>
    /// <remarks>
    /// Only when Shubbak's idea of focus has not moved. A genuine focus change is
    /// two windows' worth of work and belongs to <see cref="ApplyFocusBorder"/>;
    /// this is for the case where nothing changed as far as the tree is concerned
    /// and the window cleared its own border anyway.
    /// </remarks>
    private void ReassertFocusBorder()
    {
        if (_borderedWindow is not { } window) return;
        if (!ReferenceEquals(_wm.FocusedWindow, window)) return;
        if (!Win32Window.Exists((nint)window.Handle)) return;

        ApplyBorder(window, ColourFor(window, focused: true));
    }

    private static void ApplyBorder(WindowNode window, string? colour)
    {
        nint handle = (nint)window.Handle;

        if (!Colour.TryParse(colour, out Colour parsed))
        {
            WindowActions.ClearBorderColour(handle);
            return;
        }

        // Alpha is discarded on purpose here rather than by accident. DWMWA_BORDER_COLOR
        // takes a COLORREF, which has nowhere to put it. The shared parser accepts
        // #RRGGBBAA because the bar can honour it; this is the one caller that cannot,
        // and the copy that used to live here quietly accepted eight digits and threw
        // the alpha away without either of those being a decision.
        WindowActions.SetBorderColour(handle, parsed.R, parsed.G, parsed.B);
    }

    // ---- monitors ----------------------------------------------------------

    private void SyncMonitors()
    {
        IReadOnlyList<MonitorInfo> monitors = MonitorSource.Enumerate();

        // Startup and resume must know the system's animation policy before the
        // first layout or IPC reply. Waiting for the periodic poll left the initial
        // pass using the default "allowed", even when Windows had disabled motion.
        RefreshDisplayPreferences(monitors);
        SyncMonitors(monitors);
        _lastMonitorSyncTicks = Stopwatch.GetTimestamp();
    }

    private void SyncMonitors(IReadOnlyList<MonitorInfo> current)
    {
        // No monitors is not a shape the desktop takes; it is an answer the enumeration
        // gives while a remote session detaches its display, while a driver resets, and
        // when the callback stops early. Syncing to it would remove the last monitor,
        // and the tree removes a last monitor by detaching it with every workspace and
        // every window still inside - there is nowhere to migrate them - so nothing on
        // it is reachable again: the display that comes back gets a fresh node and fresh
        // workspaces, the old windows stay managed and stay cloaked, and the only way out
        // is a restart. Left alone, the tree keeps yesterday's monitors until today's are
        // known, which is what every window on them needs.
        if (current.Count == 0)
        {
            if (_wm.Root.Monitors.Count > 0 && !_warnedOfNoMonitors)
            {
                _warnedOfNoMonitors = true;
                Log.Warn(LogCategory.Monitor, "the display enumeration returned no monitors; keeping the ones known until it returns some");
            }

            return;
        }

        if (_warnedOfNoMonitors)
        {
            _warnedOfNoMonitors = false;
            Log.Info(LogCategory.Monitor, $"the display enumeration returned {current.Count} monitor(s) again");
        }

        // Asked here and nowhere else. The enumeration runs twice a second for the life
        // of the process; this runs when it has changed, which is a dock, an undock or
        // a cable - and is the only time the answer can be different.
        IReadOnlyList<DisplayTarget> targets = DisplayTopology.Targets();
        DisplayTopologyKind topology = DisplayTopology.Current();

        foreach (MonitorInfo info in current)
        {
            MonitorNode? existing = _wm.Root.FindMonitor(info.DeviceId);

            if (existing is null)
            {
                var monitor = new MonitorNode(info.DeviceId, info.Bounds, info.WorkArea, info.Dpi)
                {
                    IsPrimary = info.IsPrimary,
                };

                Identify(monitor, targets);
                NameMonitor(monitor);
                Publish(_wm.AddMonitor(monitor));

                Log.Info(LogCategory.Wm, $"monitor {DescribeIdentity(monitor)}");
            }
            else
            {
                // Primary can move without the enumeration changing shape, and the
                // names depend on it.
                existing.IsPrimary = info.IsPrimary;
                Identify(existing, targets);
                NameMonitor(existing);
                Publish(_wm.UpdateMonitor(existing, info.Bounds, info.WorkArea, info.Dpi));
            }
        }

        // Monitors that vanished have their workspaces migrated, never discarded:
        // undocking must not strand every window on a display that came back.
        foreach (MonitorNode monitor in _wm.Root.Monitors.ToArray())
        {
            if (!current.Any(m => string.Equals(m.DeviceId, monitor.DeviceId, StringComparison.OrdinalIgnoreCase)))
                Publish(_wm.RemoveMonitor(monitor));
        }

        if (topology != _displayTopology)
        {
            _displayTopology = topology;
            _contexts.MarkDirty();
            Log.Info(LogCategory.Wm, $"display topology: {topology.ToString().ToLowerInvariant()}");
        }

        ReportUnmatchedMonitorDefinitions();
        CreateConfiguredWorkspaces();

        // The other half of the migration above. A workspace pushed off a vanishing
        // monitor is put back when the monitor returns; one whose home is named by
        // config and has just been named for the first time is put there too.
        RehomeWorkspaces();

        // The work area may have shrunk - a bar appearing, the taskbar moving - so
        // everything has to be re-placed against the new bounds.
        _layoutDirty = true;
    }

    /// <summary>The Win+P arrangement as of the last monitor change.</summary>
    private DisplayTopologyKind _displayTopology;

    /// <summary>
    /// Whether the empty enumeration has been remarked on; once per episode, since it
    /// is asked twice a second and a remote session can stay detached for hours.
    /// </summary>
    private bool _warnedOfNoMonitors;

    /// <summary>
    /// Attaches what the display configuration API knows about a monitor to its node.
    /// </summary>
    /// <remarks>
    /// Nothing is cleared when there is no match. A target list that has come back
    /// empty - a failed call, an odd session - should leave the node knowing what it
    /// knew rather than forgetting it.
    /// </remarks>
    private static void Identify(MonitorNode monitor, IReadOnlyList<DisplayTarget> targets)
    {
        foreach (DisplayTarget target in targets)
        {
            if (!string.Equals(target.DeviceId, monitor.DeviceId, StringComparison.OrdinalIgnoreCase)) continue;

            monitor.FriendlyName = target.FriendlyName.Length > 0 ? target.FriendlyName : null;
            monitor.DevicePath = target.DevicePath.Length > 0 ? target.DevicePath : null;
            monitor.IsInternal = target.IsInternal;
            return;
        }
    }

    /// <summary>
    /// Writes onto a monitor every name the configuration gives it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Here, because this is the one place that has both the definitions and the
    /// display. The state machine reads the result off the node and never sees a
    /// definition; the config never sees a display.
    /// </para>
    /// <para>
    /// Declaration order, so that when two definitions fit one display the one written
    /// first is the one the tree reports first - and a workspace bound to the second
    /// still finds it, since <c>IsNamed</c> checks them all.
    /// </para>
    /// </remarks>
    private void NameMonitor(MonitorNode monitor)
    {
        if (_config.Monitors.Count == 0)
        {
            if (monitor.Names.Count > 0) monitor.Names = [];
            return;
        }

        var attributes = new MonitorAttributes(
            monitor.DeviceId, monitor.FriendlyName, monitor.DevicePath, monitor.IsInternal, monitor.IsPrimary);

        List<string> names = [];

        foreach (MonitorDefinition definition in _config.Monitors.Values)
            if (definition.Matches(attributes)) names.Add(definition.Name);

        // Replaced only on change, so the log line below says something happened.
        if (names.SequenceEqual(monitor.Names, StringComparer.OrdinalIgnoreCase)) return;

        monitor.Names = names;

        Log.Info(LogCategory.Wm, names.Count > 0
            ? $"monitor {monitor.DeviceId} is {string.Join(", ", names.Select(n => $"\"{n}\""))}"
            : $"monitor {monitor.DeviceId} matches no declared monitor");
    }

    /// <summary>Re-applies every name after a reload, and says which declarations fit nothing.</summary>
    private void NameMonitors()
    {
        foreach (MonitorNode monitor in _wm.Root.Monitors) NameMonitor(monitor);

        ReportUnmatchedMonitorDefinitions();
    }

    /// <summary>
    /// Says which declared monitors describe no attached display.
    /// </summary>
    /// <remarks>
    /// The loader cannot know what is attached, so this is where a definition that fits
    /// no display gets reported: once per monitor change and once per reload, rather
    /// than every two seconds. A laptop's "dock" monitor is expected to match nothing
    /// while undocked, so this is information rather than a warning.
    /// </remarks>
    private void ReportUnmatchedMonitorDefinitions()
    {
        foreach (MonitorDefinition definition in _config.Monitors.Values)
        {
            if (_wm.Root.Monitors.Any(m => m.IsNamed(definition.Name))) continue;

            Log.Info(LogCategory.Config,
                $"monitor \"{definition.Name}\" matches none of the {_wm.Root.Monitors.Count} attached display(s); " +
                "workspaces bound to it stay where they are. `shubbak monitors` prints what each display reports.");
        }
    }

    /// <summary>
    /// Puts workspaces back where the config says they live, and says so.
    /// </summary>
    private void RehomeWorkspaces()
    {
        WmResult result = _wm.RehomeWorkspaces();

        foreach (WmEvent wmEvent in result.Events)
        {
            if (wmEvent is WorkspaceMoved moved)
            {
                Log.Info(LogCategory.Wm,
                    $"workspace \"{moved.Workspace.Name}\" back on {moved.To.DeviceId} from {moved.From.DeviceId}");
            }
        }

        Publish(result);
    }

    /// <summary>One line saying what a monitor is, for the log and the report.</summary>
    private static string DescribeIdentity(MonitorNode monitor) =>
        $"{monitor.DeviceId} {monitor.Bounds.Width}x{monitor.Bounds.Height} @ {monitor.Dpi} dpi" +
        $"{(monitor.IsPrimary ? ", primary" : "")}" +
        $"{(monitor.IsInternal switch { true => ", built-in", false => ", external", null => "" })}" +
        $"{(monitor.FriendlyName is { } name ? $", \"{name}\"" : "")}" +
        $"{(monitor.DevicePath is { } path ? $", {path}" : "")}";

    private void CreateConfiguredWorkspaces()
    {
        for (int index = 0; index < _config.Workspaces.Count; index++)
        {
            WorkspaceConfig declared = _config.Workspaces[index];

            ILayout? layout = declared.Layout is not null &&
                              LayoutRegistry.TryResolve(declared.Layout, out ILayout resolved)
                ? resolved
                : null;

            // Already here, so its settings are brought up to date rather than the
            // whole declaration being skipped. Reloading otherwise appeared to do
            // nothing for the settings people most often change - a workspace's
            // display name, which monitor it prefers, where it sits in the bar -
            // because the workspace it applied to already existed by name.
            if (_wm.Root.FindWorkspace(declared.Name) is { } existing)
            {
                existing.DisplayName = declared.DisplayName;
                existing.PreferredMonitorIndex = declared.BindToMonitor;
                existing.PreferredMonitorName = declared.BindToMonitorName;
                existing.SortIndex = index;
                existing.IsTransient = false;

                // Only when the config names one: a workspace whose layout the user
                // has since changed by keystroke should keep it.
                if (layout is not null) existing.Layout = layout;

                continue;
            }

            var workspace = new WorkspaceNode(declared.Name, layout)
            {
                DisplayName = declared.DisplayName,
                PreferredMonitorIndex = declared.BindToMonitor,
                PreferredMonitorName = declared.BindToMonitorName,
                IsTransient = false,

                // Declaration order, so the bar shows workspaces in the order the
                // user thinks in rather than the order they happened to be created.
                SortIndex = index,
            };

            // Published, so the WorkspaceCreated event reaches subscribers now rather
            // than surfacing later attached to an unrelated operation.
            Publish(_wm.AddWorkspace(workspace));
        }
    }

    // ---- config ------------------------------------------------------------

    /// <summary>
    /// Reads the configuration file and makes it the running one.
    /// </summary>
    /// <returns>
    /// Whether the file is now the configuration in force. False when it had errors and
    /// the previous configuration was kept - which the callers that edited the file on
    /// somebody's behalf need to know, because to them a refused reload looks exactly
    /// like an edit that landed.
    /// </returns>
    private bool LoadConfig(string? path, bool initial)
    {
        if (path is null)
        {
            Log.Warn(LogCategory.Config, "no config file found; using defaults");
            _ = _bindings.Load(_config);
            _rules.Load(_config);
            return true;
        }

        // Stamped before it is read, never after - see ConfigStamp for the race.
        ConfigStamp stamp = ConfigStamp.Of(path);

        ConfigLoadResult result = ConfigLoader.LoadFile(path, out string source);

        foreach (Diagnostic diagnostic in result.Diagnostics)
            Console.Error.Write(diagnostic.Render(source, path));

        // And to the log, which is the only one of the two that exists on the path that
        // matters. The daemon asks for a console with --foreground and not otherwise,
        // so started at logon every caret above was formatted and dropped on the floor -
        // leaving "the config file talks back" true only of `shubbak check-config`.
        _ = ConfigDiagnostics.Report(result.Diagnostics, path, "the window manager's settings");

        if (result.HasErrors && !initial)
        {
            // Keeping the previous config is the safe failure mode: a typo must not
            // leave a running desktop with no keybindings.
            Log.Error(LogCategory.Config, "config has errors; keeping the previously loaded configuration");
            return false;
        }

        // Remembered so the watcher can tell a save it has already loaded - its own
        // write, most often - from one it has not.
        _loadedConfigStamp = stamp;

        _baseConfig = result.Config;
        _bindingDescriptions = null;
        _contextBindingDescriptions = null;

        // The contexts are told about the new file first, so the active ones survive
        // where the file still declares them; then what is in force is the file with
        // those layered on. With none active, that is the file itself.
        IReadOnlyList<string> lostPins = _contexts.Load(_baseConfig);

        foreach (string lost in lostPins)
            Log.Warn(LogCategory.Config, $"context \"{lost}\" was pinned and is no longer declared; the pin is dropped");

        EffectiveConfig effective = ContextCascade.Apply(_baseConfig, _contexts.ActiveDefinitions());

        _config = effective.Config;
        _wm.Options = _config.ToWmOptions();
        _animation.Options = _config.Animation;

        // Tick never consults Enabled - only Retarget does - so swapping the options
        // stopped new animations and let every in-flight one run to completion. A
        // reload that turns animation off should stop the ones already moving, which is
        // what Clear is for and what nothing had ever called it for. The reload marks
        // the layout dirty, so the windows are placed at their targets on the next pass
        // rather than left wherever the motion had reached.
        if (!_config.Animation.Enabled) _animation.Clear();

        // Re-applied after the options were replaced, because assigning them wholesale
        // has just discarded whatever the system said. A reload while animations are
        // switched off in Windows, or while connected over remote desktop, would
        // otherwise turn them back on until the next monitor sync noticed.
        ApplySystemAnimationPreference();

        _committer.HideMethod = _config.HideMethod;
        _committer.KeepInTaskbar = _config.KeepInTaskbar;

        // A reload that turns the sink off puts it away; one that turns it on has the
        // pass the reload schedules to bring it out, if the workspace is empty.
        if (_config.EmptyWorkspaceFocus != EmptyWorkspaceFocus.Hold) _sink.Retire();

        // The active mode is carried across when it still exists, and named when it
        // does not. Silently dropping it left the keyboard on the default bindings
        // while the state machine, the report and the bar all still announced the mode.
        string? lostMode = _bindings.Load(_config);
        _bindings.SetOverlay(effective.OverlayBindings);

        _rules.Load(_config);

        if (lostMode is not null)
        {
            Log.Warn(LogCategory.Hook,
                $"binding mode '{lostMode}' is no longer declared; back to the default bindings");

            // Announced, so the state machine and everything reading from it agree with
            // the table. Without this the mode could not even be re-entered: SetBindingMode
            // short-circuits on an unchanged name, so the key that enables it would find
            // it already active and emit nothing at all.
            Publish(_wm.SetBindingMode(null));
        }

        ApplyLoggingConfig(initial);

        if (!initial)
        {
            // The monitor definitions may have changed, so every display is re-named
            // before the workspaces that refer to those names are brought up to date
            // and sent home. Startup does the same three in SyncMonitors.
            NameMonitors();
            CreateConfiguredWorkspaces();
            RehomeWorkspaces();

            // Forgotten, so rules are re-applied to windows that are already open.
            // The set is a cache of past verdicts, and the verdicts have just changed:
            // keeping it meant deleting an ignore rule and reloading did nothing at all
            // until the window was closed and reopened, which reads as the reload not
            // working.
            //
            // Per-window overrides are choices rather than cached rule decisions and
            // survive until the user restores default management.
            int forgotten = _windows.ForgetVerdicts();

            // The remembered process paths go with them. A reload can change which
            // executables are excluded, and every open window is about to be
            // re-examined against the new list anyway - so this costs one repeat
            // lookup per live process and removes any question of a stale path
            // surviving a reload.
            Win32Window.ForgetProcessIdentities();

            ReconsiderOpenWindows();

            // The window conditions were rebuilt with the definitions, so the desktop
            // is read into them again; the first tick then decides the contexts against
            // the new file.
            SeedContextFacts();

            Log.Info(LogCategory.Config,
                $"reloaded: {_config.Keybindings.Count} keybindings, {_config.Rules.Count} rules, " +
                $"{forgotten} previously excluded window(s) re-examined" +
                $"{(_contexts.Count > 0 ? $", {_contexts.Count} context(s)" : "")}");
        }

        // The watcher follows the setting in the file it watches, so turning it off
        // in the file is the last save it reacts to.
        SyncConfigWatcher();

        return true;
    }

    // ---- editing the configuration on somebody's behalf --------------------------

    /// <summary>What the file looked like when it was last loaded.</summary>
    private ConfigStamp _loadedConfigStamp;

    /// <summary>Says when the file is saved, while the setting asks for that.</summary>
    private ConfigWatcher? _configWatcher;

    /// <summary>How long a save has to be over before the file is read.</summary>
    /// <remarks>
    /// Long enough that an editor writing in place has finished, and that a
    /// write-rename has renamed; short enough that the reload still reads as the
    /// consequence of the save rather than as something that happened later.
    /// </remarks>
    private static readonly TimeSpan s_saveSettle = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Starts or stops watching the file, as the loaded setting says.
    /// </summary>
    /// <remarks>
    /// Called at the end of every load, so the watcher follows the file it watches:
    /// turning <c>reload-on-save</c> off is the last save it reacts to, and turning it
    /// on takes a reload by the key.
    /// </remarks>
    private void SyncConfigWatcher()
    {
        bool wanted = _configPath is not null && _config.ReloadOnSave;

        if (wanted == (_configWatcher is not null)) return;

        if (!wanted)
        {
            _configWatcher!.Dispose();
            _configWatcher = null;
            Log.Info(LogCategory.Config, "no longer reloading on save");
            return;
        }

        try
        {
            // Onto the loop, where the configuration lives. InvokeAsync wakes the loop,
            // which matters when the daemon is suspended and would otherwise wait for
            // ever - a suspended daemon is exactly one somebody might be reconfiguring.
            _configWatcher = new ConfigWatcher(_configPath!, s_saveSettle, () => _ = InvokeAsync(ReloadIfSaved));

            Log.Info(LogCategory.Config, $"reloading on save; watching {_configPath}");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Log.Warn(LogCategory.Config, $"cannot watch {_configPath} for saves: {ex.Message}");
        }
    }

    /// <summary>
    /// Reloads the file after a save, unless the save is one already loaded.
    /// </summary>
    /// <remarks>
    /// The daemon's own writes - a rule added over the pipe - are saves like any other
    /// as far as the folder is concerned, and each was followed by a reload of exactly
    /// what was written. Comparing the file against the stamp taken at that reload is
    /// what keeps every such edit from being loaded twice.
    /// </remarks>
    /// <returns>Whether a reload was attempted - the value <see cref="InvokeAsync{T}"/> wants.</returns>
    private bool ReloadIfSaved()
    {
        if (_configPath is null) return false;

        if (ConfigStamp.Of(_configPath) == _loadedConfigStamp)
        {
            Log.Debug(LogCategory.Config, "config saved, but it is the file already loaded; not reloading");
            return false;
        }

        Log.Info(LogCategory.Config, "config saved; reloading");

        bool accepted = LoadConfig(_configPath, initial: false);
        _layoutDirty = true;

        // Announced as the key's reload is, and whatever the outcome, for the same
        // reason: the bar and the palette read the same file and want to know it moved.
        // The outcome rides along, so that they can also know whether to follow it.
        Publish(new WmResult(true, [new ConfigReloaded(_configPath, accepted)]));

        return true;
    }

    /// <summary>Whether the pipe may add and remove rules in the file.</summary>
    internal bool AllowConfigEditsOverIpc => _config.AllowConfigEditsOverIpc;

    /// <summary>The configuration file in effect, or null when running on defaults.</summary>
    internal string? ConfigPath => _configPath;

    internal IReadOnlyDictionary<string, AppDefinition> LoadedApps => _config.Apps;

    /// <summary>
    /// The configuration file as <c>query config-path</c> reports it: which one, and
    /// whether the disk has moved on from what was loaded.
    /// </summary>
    /// <remarks>
    /// On the message loop, because the stamp of the last load lives there. One stat
    /// of the file, which is what the save watcher does for every save; nothing is
    /// read. Stale after a save the daemon did not follow - <c>reload-on-save</c> off,
    /// or a reload it refused - and after the file is gone, which is also not what was
    /// loaded.
    /// </remarks>
    internal ConfigFileInfo DescribeConfigFile() =>
        new(_configPath, _configPath is { } path && ConfigStamp.Of(path) != _loadedConfigStamp);

    /// <summary>
    /// Adds rules to the configuration file and reloads it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The daemon edits the file rather than the client, for three reasons that all
    /// point the same way. The daemon knows which file is in effect - the client's
    /// resolution of the search order need not agree with a daemon started with
    /// <c>--config</c>. The daemon has the loader, and validates the result as it would
    /// load it before a byte is written. And the reload has to happen here anyway.
    /// </para>
    /// <para>
    /// On the message loop, because it reads and rewrites the running configuration.
    /// </para>
    /// </remarks>
    /// <param name="addition">What to add, and for which window.</param>
    /// <param name="requestedBy">Who asked, for the log and the marker.</param>
    /// <param name="refusal">Why nothing was done, when nothing was.</param>
    internal RuleChange? AddRule(RuleAddition addition, string requestedBy, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(addition);

        if (!MayEditConfig(out refusal, out string? path, out ConfigText? file)) return null;

        string marker = $"{ConfigEditor.Marker} on {DateTime.Now:yyyy-MM-dd}" +
            (addition.Source is { Length: > 0 } source ? $" from {source}" : string.Empty);

        ConfigEdit edit = ConfigEditor.PlanAddition(file!.Text, addition.Kdl, _config.AllowShellExecOverIpc, marker);

        return CommitEdit(edit, path!, file, addition.Handle, requestedBy, "added", out refusal);
    }

    /// <summary>Removes one rule from the configuration file and reloads it.</summary>
    /// <param name="removal">Which rule, as a report identified it, and for which window.</param>
    /// <param name="requestedBy">Who asked, for the log.</param>
    /// <param name="refusal">Why nothing was done, when nothing was.</param>
    internal RuleChange? RemoveRule(RuleRemoval removal, string requestedBy, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(removal);

        if (!MayEditConfig(out refusal, out string? path, out ConfigText? file)) return null;

        ConfigEdit edit = ConfigEditor.PlanRemoval(file!.Text, removal.Name, removal.Line);

        return CommitEdit(edit, path!, file, removal.Handle, requestedBy, "removed", out refusal);
    }

    /// <summary>The gate every edit passes, and the file it edits.</summary>
    private bool MayEditConfig(out string? refusal, out string? path, out ConfigText? file)
    {
        path = _configPath;
        file = null;

        if (!_config.AllowConfigEditsOverIpc)
        {
            refusal = "The window manager is not accepting configuration edits over the pipe. " +
                "Remove general { allow-config-edits-over-ipc #false } to permit them, or edit the file by hand.";
            return false;
        }

        if (path is null)
        {
            refusal = "No configuration file is loaded - the window manager is running on defaults. " +
                "Run `shubbak config init` and restart it, then try again.";
            return false;
        }

        try
        {
            file = ConfigFile.Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            refusal = $"The configuration file could not be read: {ex.Message}";
            return false;
        }

        refusal = null;
        return true;
    }

    /// <summary>Writes a planned edit, reloads, and says what became of the window.</summary>
    private RuleChange? CommitEdit(
        ConfigEdit edit, string path, ConfigText file, long? handle, string requestedBy, string verb, out string? refusal)
    {
        if (!edit.Accepted)
        {
            // Rendered against the text the diagnostics point into - the planned file,
            // for a rule that would not load - so the carets land on the right lines.
            string about = edit.Text.Length > 0 ? edit.Text : file.Text;

            refusal = edit.Diagnostics.Count == 0
                ? edit.Refusal
                : $"{edit.Refusal}\n{string.Join('\n', edit.Diagnostics.Select(d => d.Render(about, path).TrimEnd()))}";

            Log.Warn(LogCategory.Config, $"rule not {verb} for {requestedBy}: {edit.Refusal}");
            return null;
        }

        bool wasManaged = handle is { } before && _windows.IsManaged((nint)before);

        try
        {
            ConfigFile.Write(path, edit.Text, file.HasBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            refusal = $"The configuration file could not be written: {ex.Message}";
            Log.Error(LogCategory.Config, $"could not write {path} on behalf of {requestedBy}", ex);
            return null;
        }

        Log.Info(LogCategory.Config,
            $"{verb} rule {string.Join(", ", edit.Names.Select(n => $"\"{n}\""))} at line {edit.Line} of {path} for {requestedBy}");

        // The ordinary reload, gate and all, and announced the same way, so the bar
        // and the palette re-read the file at the same moment they would for the key.
        bool reloaded = LoadConfig(path, initial: false);
        _layoutDirty = true;
        Publish(new WmResult(true, [new ConfigReloaded(path, reloaded)]));

        refusal = null;

        return new RuleChange(
            path,
            edit.Line,
            edit.Names,
            edit.RuleText,
            reloaded,
            handle is { } after ? DescribeOutcome((nint)after, wasManaged, reloaded) : null);
    }

    /// <summary>What the reload did to the window a rule was written for, in a sentence.</summary>
    private string DescribeOutcome(nint handle, bool wasManaged, bool reloaded)
    {
        string name = Win32Window.Exists(handle)
            ? $"\"{Win32Window.GetTitle(handle).Truncate(40)}\""
            : "the window";

        if (!reloaded) return $"The reload was refused, so nothing changed for {name}.";
        if (!Win32Window.Exists(handle)) return "The window has since closed.";

        bool isManaged = _windows.IsManaged(handle);

        return (wasManaged, isManaged) switch
        {
            (true, false) => $"{name} was released.",
            (false, true) => $"{name} was adopted.",
            (true, true) when _windows.OverrideFor(handle) == WindowManagementMode.Managed =>
                $"{name} is still managed by its per-window override; Restore default management lets the rules decide again.",
            (false, false) when _windows.OverrideFor(handle) == WindowManagementMode.Unmanaged =>
                $"{name} is still unmanaged by its per-window override; Restore default management lets the rules decide again.",
            (true, true) => $"{name} is still managed.",
            _ => $"{name} is still unmanaged.",
        };
    }

    /// <summary>
    /// Re-runs the management decision over every window currently on the desktop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both directions. A rule that has just been added has to be able to release a
    /// window that is already managed, and a rule that has just been deleted has to be
    /// able to take one on - otherwise editing rules appears to do nothing until the
    /// application in question is restarted, which is a miserable way to work out
    /// whether a matcher is right.
    /// </para>
    /// <para>
    /// Windows the built-in filter rejects are not remembered, so they would be
    /// reconsidered on their next event anyway; a settled desktop may simply not
    /// produce one for a long time, and after a reload the user is watching for the
    /// change they just made.
    /// </para>
    /// </remarks>
    private void ReconsiderOpenWindows()
    {
        // Copied: releasing a window mutates the dictionary being walked.
        foreach (nint handle in _windows.HandlesSnapshot())
        {
            if (!Win32Window.Exists(handle)) continue;
            if (_windows.OverrideFor(handle) == WindowManagementMode.Managed) continue;
            if (_rules.IgnoringRule(ToAttributes(handle)) is not { } ignoring) continue;

            Log.Info(LogCategory.Rule,
                $"releasing 0x{handle:X} \"{Win32Window.GetTitle(handle).Truncate(40)}\": " +
                $"rule \"{ignoring.Name}\" (line {ignoring.Span.Start.Line}) now excludes it");

            TryUnmanage(handle, WindowExclusion.ByRule(ignoring));
        }

        foreach (nint handle in Win32Window.EnumerateTopLevel())
        {
            if (_windows.IsManaged(handle)) continue;

            TryManage(handle);
        }
    }

    /// <summary>
    /// Applies the config's logging settings.
    /// </summary>
    /// <remarks>
    /// Command line flags win. Someone who launched with <c>--log-level trace</c> is
    /// mid-investigation, and having a config reload silently drop them back to
    /// <c>info</c> would throw away exactly the detail they were collecting.
    /// </remarks>
    private void ApplyLoggingConfig(bool initial)
    {
        if (_logLevelFromCommandLine) return;

        if (Log.Level != _config.LogLevel)
        {
            Log.Level = _config.LogLevel;
            Log.Info(LogCategory.Config, $"log level set to {_config.LogLevel} by config");
        }

        if (initial && _config.LogFile is { Length: > 0 } file && Log.FilePath is null)
        {
            try
            {
                Log.OpenFile(file);
                Log.Info(LogCategory.Config, $"logging to {Log.FilePath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error(LogCategory.Config, $"could not open log file '{file}'", ex);
            }
        }
    }

    private void RunStartupCommands()
    {
        foreach (string command in _config.StartupCommands)
        {
            const string Prefix = "shell-exec ";

            if (command.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                ShellExecute(command[Prefix.Length..]);
            else
                ShellExecute(command);
        }
    }

    /// <summary>
    /// Waits for the usable area of each monitor to stop changing before the first
    /// layout.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A bar reserves its strip of the screen by registering an appbar, and the shell
    /// only shrinks the work area once it has. Shubbak launches the bar itself, from
    /// the startup commands, so at that instant the work area is still the whole
    /// screen.
    /// </para>
    /// <para>
    /// Laying out immediately therefore placed every window over the full display -
    /// including the strip the bar was about to take - and the periodic monitor check
    /// only noticed up to two seconds later. Every start began with the windows
    /// briefly too big, sliding down and shrinking as the bar appeared underneath
    /// them.
    /// </para>
    /// <para>
    /// Bounded, and skipped entirely when nothing was launched: waiting is only worth
    /// it when something was asked to start. A bar that never appears costs the
    /// deadline once, at startup, rather than a visible jump on every start.
    /// </para>
    /// </remarks>
    private void SettleWorkArea()
    {
        if (_config.StartupCommands.Count == 0) return;

        const double DeadlineMs = 1_000;
        const int PollMs = 50;

        // Real elapsed time, not the sum of the sleeps we asked for.
        //
        // This loop used to count `waited += 50` per iteration and stop at a thousand,
        // which is a limit of twenty iterations wearing a deadline's clothes. When
        // something inside an iteration was slow the loop had no idea: a start that
        // took eleven and a half seconds reported "work area settled after 200 ms",
        // because two hundred was all it had ever been counting.
        long started = Stopwatch.GetTimestamp();

        bool changed = false;
        int stable = 0;

        while (Since(started) < DeadlineMs)
        {
            Thread.Sleep(PollMs);

            // Enumerated once per pass and handed to both, rather than each asking the
            // display configuration for itself - twenty iterations of that is forty
            // full enumerations at every start.
            IReadOnlyList<MonitorInfo> monitors = MonitorSource.Enumerate();

            if (MonitorLayoutChanged(monitors))
            {
                long syncing = Stopwatch.GetTimestamp();

                SyncMonitors(monitors);

                // Narrows a slow settle to its cause. Reconciling monitors republishes
                // every workspace, so it is the expensive half and the one worth timing.
                if (Since(syncing) >= 50)
                    Log.Debug(LogCategory.Monitor, $"monitor sync took {Since(syncing):F0} ms");

                changed = true;
                stable = 0;
                continue;
            }

            // Waits for the change, then for it to stop: returning on stillness alone
            // would return immediately, before the bar had registered anything, which
            // is the state this exists to avoid.
            if (changed && ++stable >= 2)
            {
                Log.Debug(LogCategory.Monitor, $"work area settled after {Since(started):F0} ms");
                return;
            }
        }

        // Neither outcome was reported before. Falling out of the loop having seen the
        // work area move but never settle is the interesting case, and it said nothing
        // at all - so a bar that kept resizing itself looked exactly like a bar that
        // had never registered.
        Log.Debug(
            LogCategory.Monitor,
            changed
                ? $"work area still moving after {Since(started):F0} ms; laying out anyway"
                : "work area unchanged after startup commands");
    }

    // ---- plumbing ----------------------------------------------------------

    private void Publish(WmResult result)
    {
        if (result.Events.Count == 0) return;

        long beforePublish = GC.GetAllocatedBytesForCurrentThread();

        try
        {
            PublishCore(result);
        }
        finally
        {
            _publishAllocation.Record(GC.GetAllocatedBytesForCurrentThread() - beforePublish);
        }
    }

    private void PublishCore(WmResult result)
    {
        // Corrected after the batch rather than inside it, so the state machine is not
        // mutated while its own events are being walked.
        bool undeclaredMode = false;

        foreach (WmEvent wmEvent in result.Events)
        {
            if (wmEvent is WindowUnmanaged removed) Icons.Forget((nint)removed.Handle);
            // Binding mode lives in two places: the state machine, which reports it,
            // and the lookup table, which enforces it.
            if (wmEvent is BindingModeChanged mode)
            {
                if (_bindings.SetMode(mode.Mode))
                {
                    ReportBindingMode(mode.Mode);
                }
                else
                {
                    // No such mode. The table stays on the defaults, so the state
                    // machine must not be left claiming otherwise - it reported success,
                    // logged the mode as active, and the bar showed it, while every
                    // keystroke went on resolving against the default bindings.
                    Log.Warn(LogCategory.Hook,
                        $"binding mode '{mode.Mode}' is not declared in the config; " +
                        $"staying on the default bindings. Declared: " +
                        $"{(_bindings.ModeNames.Any() ? string.Join(", ", _bindings.ModeNames) : "none")}");

                    undeclaredMode = true;
                }
            }

            // Membership is the one state change that alters how a window behaves for
            // the rest of its life and reports itself nowhere else. Said out loud for
            // the same reason a swallowing binding mode is.
            if (wmEvent is WindowTagsChanged tagged) ReportTags(tagged);

            // Paused means Shubbak's hands are off the desktop, and a window of its own
            // eligible to be handed the keyboard is a hand still on it: the next window
            // to close would leave the foreground on the sink with nothing arranging
            // anything. Hidden, it is skipped. Resuming asks for one pass, which brings
            // it back if the workspace is still empty - a resume with nothing changed
            // underneath would otherwise schedule none, and leave the keyboard on the
            // desktop for exactly the launcher-then-other-monitor case the sink is for.
            if (wmEvent is PauseChanged paused)
            {
                if (paused.Paused) _sink.Retire();
                else if (_config.EmptyWorkspaceFocus == EmptyWorkspaceFocus.Hold) _layoutDirty = true;
            }

            if (wmEvent is CommandRejected rejected)
            {
                // At info when the reason is that the window in front is not managed.
                // That refusal is the one a user meets by pressing a key and watching
                // nothing happen, with no way to tell whether the binding is broken,
                // the window is unusual, or the window manager has stopped. The others
                // are ordinary - focusing left from the leftmost window - and stay at
                // debug where they belong.
                if (rejected.Reason.Contains("is not managed", StringComparison.Ordinal))
                    Log.Info(LogCategory.Command, $"{rejected.Command}: {rejected.Reason}");
                else
                    Log.Debug(LogCategory.Command, $"rejected {rejected.Command}: {rejected.Reason}");
            }

            // A window that has just left or rejoined the tiling flow may be owed a
            // different border colour, and that is not a focus change, so nothing else
            // would repaint it - least of all for a window that is not the focused one.
            if (wmEvent is WindowStateChanged changed)
            {
                ReconcileMinimised(changed.Window);

                // A state change to or from Maximised that came from a command is the
                // tree's own doing; the maximise detection must not read the flag's lag
                // as the user undoing it. See NativeMaximise.
                if (changed.Previous == WindowState.Maximised || changed.Current == WindowState.Maximised)
                    _maximiseGrace[(nint)changed.Window.Handle] = Stopwatch.GetTimestamp();

                if (_config.Effects.Enabled) RefreshBorderFor((nint)changed.Window.Handle);
            }

            // Whatever a context can read has just moved, so the engine looks again on
            // the next tick. A flag, not an evaluation: a workspace switch emits a dozen
            // events and the contexts should be decided once against the result.
            if (_contexts.Count > 0 && ConcernsContexts(wmEvent)) _contexts.MarkDirty();

            // Asked before the payload is built, not after. Payload is a full JSON
            // serialisation and it is an argument, so it used to run whether or not
            // anybody was connected and whether or not anybody connected had asked for
            // this topic - Publish only discovers there is nobody to send it to once
            // the string already exists.
            //
            // Measured, this was the largest single allocator on the daemon thread: a
            // p99 of about 64 KB per call, ahead of the layout pass. A workspace switch
            // emits a dozen events.
            if (_ipc is { } ipc && ipc.HasSubscribers(wmEvent.Topic))
                ipc.Publish(wmEvent.Topic, StateProjection.Payload(wmEvent, _wm));
        }

        // Only when something can actually have moved.
        //
        // Every event used to mark the layout dirty, which is correct and costs more
        // than it looks: a pending pass re-arranges the whole tree, reads the position
        // of every visible window, shortens the pump's wait from 250 ms to 7 ms, and
        // raises the system timer resolution to 1 ms. The last of those is machine-wide
        // rather than ours, so a window retitling itself several times a second - a
        // playing video, a terminal showing its directory - held the whole computer at
        // a fine timer for passes that could not move anything.
        if (result.Events.AffectGeometry()) _layoutDirty = true;

        // Why the pass is happening, recorded while it is still known. A workspace
        // switch and a layout change look different on purpose, and each has its own
        // duration and curve in the config.
        if (result.Events.LayoutAnimationKind() is { } animation) _pendingLayoutKind = animation;

        // One level of recursion, and it terminates: clearing the mode is always
        // accepted by the table, so this cannot come back here a second time.
        if (undeclaredMode) Publish(_wm.SetBindingMode(null));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Belt and braces: Run() restores on its way out, but Dispose is also
        // reached after an exception or a Ctrl+C that unwound differently. Restoring
        // twice is harmless; restoring never is not.
        try
        {
        RestoreConcealedWindows();
        ClearBordersOnShutdown();

        }
        catch (Exception ex)
        {
            Log.Error(LogCategory.Window, "could not restore concealed windows", ex);
        }

        // Same reasoning, and the same belt and braces. Clearing a border twice is a
        // second call telling the compositor what it already did.
        try
        {
            ClearBordersOnShutdown();
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory.Window, "could not clear window borders", ex);
        }

        _keyboard?.Dispose();
        _winEvents?.Dispose();
        _resumeHotKey.Dispose();
        _activityProbe.Dispose();

        // Before the loop goes, so a save landing now has no loop to be posted to.
        _configWatcher?.Dispose();
        _configWatcher = null;

        // Before the loop goes: removing the icon needs the window it belongs to, and
        // an icon left behind is a ghost the user has to hover over to clear.
        _tray.Dispose();

        // Likewise before the loop goes, and after the windows are back: if the sink
        // holds the keyboard it hands it to the desktop on the way out, which needs
        // this thread able to make that call.
        _sink.Dispose();

        // Process-wide, so leaving it raised would outlive the reason for it.
        _timerResolution.Dispose();
        _loop.Dispose();

        if (_ipc is not null) _ipc.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
