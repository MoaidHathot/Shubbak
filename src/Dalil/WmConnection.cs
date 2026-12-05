using System.Text.Json;
using Dalil.Core;
using Shubbak.Companion;
using Shubbak.Core.Diagnostics;
using Shubbak.Ipc;
using Shubbak.Ui.Layout;

namespace Dalil;

/// <summary>What the window manager has told us to do.</summary>
/// <param name="Signal">The signal name.</param>
/// <param name="Arguments">Anything that followed it.</param>
public readonly record struct SignalRaised(string Signal, IReadOnlyList<string> Arguments);

/// <summary>
/// Dalil's end of the pipe.
/// </summary>
/// <remarks>
/// <para>
/// Subscribes to <c>signal</c>, and to the window events that mean the list is stale.
/// It does not subscribe to everything: a title changing on a video that is playing
/// is several events a second, and rebuilding an unopened palette for each of them
/// would make an idle machine busy.
/// </para>
/// <para>
/// Everything here runs on a background thread. The window is owned by the message
/// loop, so anything reaching it is posted rather than called.
/// </para>
/// </remarks>
public sealed class WmConnection : IAsyncDisposable
{
    /// <summary>The daemon pipe, or an isolated pipe for an integration test.</summary>
    public string PipeName { get; init; } = IpcProtocol.PipeName;
    /// <summary>
    /// The topics worth reloading the window list for.
    /// </summary>
    /// <remarks>
    /// Deliberately excludes <c>window.title_changed</c>. It is by far the most
    /// frequent event on a desktop - a playing video produces one every few frames -
    /// and a title that has changed while the palette is closed is read fresh the
    /// next time it opens.
    /// </remarks>
    private const string Topics =
        IpcProtocol.SignalTopic +
        ",window.managed,window.unmanaged,window.focused,window.state_changed," +
        "workspace.activated,config.reloaded,wm.paused,wm.suspended,context.changed," +
        IpcProtocol.ShutdownTopic + "," + IpcProtocol.ResyncTopic;

    private readonly CancellationTokenSource _stopping = new();
    private EventPump? _pump;

    /// <summary>Raised on a background thread when the window manager signals.</summary>
    public event Action<SignalRaised>? Signalled;

    /// <summary>Raised on a background thread when the window list may have changed.</summary>
    public event Action? Stale;

    internal event Action<long>? Unmanaged;
    internal event Action? Resync;

    /// <summary>
    /// Raised on a background thread when a connection to the window manager has been
    /// made - at startup, and again after every reconnection.
    /// </summary>
    /// <remarks>
    /// For the one read the palette makes before it is asked for anything. The lists
    /// used to be read only when the palette opened, so the first open of a session
    /// showed an empty box - two rows tall, saying "Nothing to show" - for the hundred
    /// milliseconds the read took, and then grew into the list. Every later open had
    /// the previous open's lists to show meanwhile. One read at connection time gives
    /// the first open the same start as the rest, and costs one read per connection
    /// rather than one per event, which is the price <see cref="Stale"/> is careful
    /// not to pay for a closed palette.
    /// </remarks>
    public event Action? Connected;

    /// <summary>
    /// Raised on a background thread when the window manager is going away. The
    /// argument is whether it asked everything to go with it.
    /// </summary>
    public event Action<bool>? ShuttingDown;

    /// <summary>Raised on a background thread when the configuration was reloaded.</summary>
    public event Action? Reloaded;

    public void Start()
    {
        _pump = BuildPump();
        _pump.Start();
    }

    /// <summary>Asks the window manager to run a command.</summary>
    public async Task SendAsync(string command, Action<string>? failure = null)
    {
        try
        {
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), _stopping.Token).ConfigureAwait(false);

            IpcResponse response = await client
                .SendAsync("command", command, _stopping.Token).ConfigureAwait(false);

            if (!response.Ok)
            {
                Log.Warn(LogCategory.Ipc, $"'{command}' was refused: {response.Error}");
                failure?.Invoke(response.Error ?? "The window manager refused the command.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(LogCategory.Ipc, $"could not send '{command}': {ex.Message}");
            failure?.Invoke($"Could not ask the window manager: {ex.Message}");
        }
    }

    /// <summary>
    /// Asks the window manager for the icons of some windows, as pixels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One connection for the lot rather than one per window: a palette lists dozens,
    /// and connecting costs about as much as asking. Sequential on that connection,
    /// which is what the pipe does anyway; the window manager's own cache means every
    /// window but the ones it has never been asked about answers in well under a
    /// millisecond.
    /// </para>
    /// <para>
    /// A window the window manager has no icon for gets a null entry rather than no
    /// entry, so the caller can remember the absence and stop asking. A connection that
    /// fails partway returns what it had; the rest is asked about next time.
    /// </para>
    /// </remarks>
    /// <param name="handles">The windows.</param>
    /// <param name="preferredSize">Roughly the size they will be drawn at, in pixels.</param>
    public async Task<IReadOnlyDictionary<long, ImageBitmap?>> ReadIconsAsync(IReadOnlyList<long> handles, int preferredSize)
    {
        ArgumentNullException.ThrowIfNull(handles);

        var icons = new Dictionary<long, ImageBitmap?>(handles.Count);

        await ReadIconsAsync(handles, preferredSize, (h, icon) => icons[h] = icon, CancellationToken.None).ConfigureAwait(false);
        return icons;
    }

    internal async Task ReadIconsAsync(IReadOnlyList<long> handles, int preferredSize, Action<long, ImageBitmap?> receive, CancellationToken token)
    {
        if (handles.Count == 0) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, token);
        try
        {
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), lifetime.Token).ConfigureAwait(false);

            foreach (long handle in handles)
            {
                IpcResponse response = await client
                    .SendAsync(WindowIcon.Method, $"{handle} {preferredSize}", lifetime.Token)
                    .ConfigureAwait(false);

                receive(handle, response.Ok && response.Data is { } json ? DecodeIcon(json) : null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(LogCategory.Ipc, $"could not read window icons: {ex.Message}");
        }
    }

    /// <summary>A <see cref="WindowIcon"/>'s JSON as a bitmap, or null if it is not one.</summary>
    private static ImageBitmap? DecodeIcon(string json)
    {
        try
        {
            WindowIcon? icon = JsonSerializer.Deserialize(json, IpcJsonContext.Default.WindowIcon);

            return icon is null ? null : ImageBitmap.FromBase64Bgra(icon.Width, icon.Height, icon.Pixels);
        }
        catch (JsonException ex)
        {
            Log.Warn(LogCategory.Ipc, $"malformed icon payload: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Asks the window manager to describe a window.
    /// </summary>
    /// <remarks>
    /// The one request the palette makes whose answer it shows rather than acts on.
    /// The window manager already assembles this report - styles, cloak state, tags,
    /// and which rules matched - and until now only the command line could ask for it,
    /// which is the wrong place: by the time you are asking why a window is behaving
    /// oddly, you are looking at it, not at a shell.
    /// </remarks>
    /// <returns>
    /// The report, or null with the reason in <paramref name="failure"/>. The two are
    /// kept apart because the palette draws them differently: a report becomes a list
    /// of labelled facts, and a failure is one line saying why there is none.
    /// </returns>
    public async Task<WindowReport?> InspectAsync(long handle, Action<string> failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        try
        {
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), _stopping.Token).ConfigureAwait(false);

            IpcResponse response = await client
                .SendAsync("inspect", handle.ToString(System.Globalization.CultureInfo.InvariantCulture), _stopping.Token)
                .ConfigureAwait(false);

            if (!response.Ok)
            {
                failure(response.Error ?? "The window manager would not describe it.");
                return null;
            }

            WindowReport? report = response.Data is { Length: > 0 } json
                ? JsonSerializer.Deserialize(json, IpcJsonContext.Default.WindowReport)
                : null;

            // Not a version mismatch: the protocol version is in the pipe name, so a
            // daemon from another release is never reached in the first place. Getting
            // here means the report itself was empty or malformed - said plainly,
            // because "Nothing to report" for a window that plainly exists sends
            // somebody looking for a bug in the wrong place.
            if (report is null) failure("The window manager sent a report that could not be read.");

            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(LogCategory.Ipc, $"could not inspect {handle:X}: {ex.Message}");
            failure($"Could not ask: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Asks the window manager which contexts hold right now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a key that runs an action tied to a context, which has to be judged against
    /// what holds at the keystroke rather than what held when the palette last read
    /// the world. The palette reads only while it is open, so for one that has been
    /// closed since the morning the last reading is the morning's - and "Start focus
    /// timer" refused because a timer that ended hours ago was still holding the
    /// context is the palette being wrong in a way nothing on screen explains.
    /// </para>
    /// <para>
    /// The context list rather than the whole state: it is a few names, where the
    /// state is every window on the desktop, and the names are all that is wanted.
    /// </para>
    /// </remarks>
    /// <returns>
    /// The names that hold, in the window manager's order; empty when none do, and null
    /// when the window manager could not be asked.
    /// </returns>
    public async Task<IReadOnlyList<string>?> HeldContextsAsync()
    {
        try
        {
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), _stopping.Token).ConfigureAwait(false);

            IReadOnlyList<ContextReport> contexts = await QueryAsync(
                client, "contexts", IpcJsonContext.Default.IReadOnlyListContextReport) ?? [];

            List<string> held = [];

            for (int i = 0; i < contexts.Count; i++)
                if (contexts[i].Active) held.Add(contexts[i].Name);

            return held;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(LogCategory.Ipc, $"could not ask which contexts hold: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Asks the window manager for a report fit to attach to a bug tracker, and files it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>diagnose</c> method has existed on this pipe since the daemon did and
    /// the palette has never called it, so the only way to produce the one artefact
    /// designed to be handed to a maintainer was to open a terminal. That is exactly
    /// backwards: the report is wanted at the moment something has gone wrong on the
    /// desktop, which is the moment somebody is looking at their desktop.
    /// </para>
    /// <para>
    /// Written beside the logs rather than into the working directory, which for a
    /// process started from <c>startup-command</c> is wherever the window manager
    /// happened to be launched from - usually somewhere the user has never heard of.
    /// </para>
    /// </remarks>
    /// <returns>The path written, or null with the reason in <paramref name="failure"/>.</returns>
    public async Task<string?> DiagnoseAsync(Action<string> failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        try
        {
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), _stopping.Token).ConfigureAwait(false);

            IpcResponse response = await client
                .SendAsync("diagnose", "dalil", _stopping.Token).ConfigureAwait(false);

            if (!response.Ok || response.Data is not { Length: > 0 } markdown)
            {
                failure(response.Error ?? "The window manager would not produce a report.");
                return null;
            }

            string folder = Shubbak.Core.ShubbakPaths.StateDirectory;

            Directory.CreateDirectory(folder);

            string path = Path.Combine(
                folder,
                $"diagnose-{DateTime.Now:yyyyMMdd-HHmmss}.md");

            await File.WriteAllTextAsync(path, markdown, _stopping.Token).ConfigureAwait(false);

            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(LogCategory.Ipc, $"could not write a diagnostic report: {ex.Message}");
            failure($"Could not write it: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Asks the window manager to add rules to the configuration file and reload.
    /// </summary>
    /// <remarks>
    /// The window manager does the editing: it knows which file is in effect, it has
    /// the loader to validate with, and it has to reload anyway. The palette sends the
    /// text it showed, and says it was the palette, for the marker above the block and
    /// the log line.
    /// </remarks>
    /// <returns>What happened, or null with the reason in <paramref name="failure"/>.</returns>
    public Task<RuleChange?> AddRuleAsync(string kdl, long? handle, Action<string> failure) =>
        EditRulesAsync(
            "add-rule",
            JsonSerializer.Serialize(new RuleAddition(kdl, handle, "the palette"), IpcJsonContext.Default.RuleAddition),
            failure);

    public async Task<IReadOnlyList<PaletteEntry>> InspectRowsAsync(InspectionQuery query)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), timeout.Token).ConfigureAwait(false);
            var reply = await client.SendAsync(query.Method, query.Text, timeout.Token).ConfigureAwait(false);
            if (reply.Ok && reply.Data is { } json &&
                JsonSerializer.Deserialize(json, IpcJsonContext.Default.InspectionReport)?.Lines is { Count: > 0 } lines)
                return [.. lines.Select((line, i) => new PaletteEntry(line.Value, line.Label, [], "", Rank: lines.Count - i,
                    Expands: $"{line.Label}: {line.Value}"))];
            return PaletteEntries.ForReportFailure(reply.Error ?? "No inspection report received.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            return PaletteEntries.ForReportFailure($"Could not inspect: {ex.Message}");
        }
    }

    /// <summary>Asks the window manager to take one rule out of the configuration file and reload.</summary>
    /// <returns>What happened, or null with the reason in <paramref name="failure"/>.</returns>
    public Task<RuleChange?> RemoveRuleAsync(string name, int line, long? handle, Action<string> failure) =>
        EditRulesAsync(
            "remove-rule",
            JsonSerializer.Serialize(new RuleRemoval(name, line, handle), IpcJsonContext.Default.RuleRemoval),
            failure);

    private async Task<RuleChange?> EditRulesAsync(string method, string payload, Action<string> failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        try
        {
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), _stopping.Token).ConfigureAwait(false);

            IpcResponse response = await client.SendAsync(method, payload, _stopping.Token).ConfigureAwait(false);

            if (!response.Ok)
            {
                failure(response.Error ?? "The window manager would not change the file.");
                return null;
            }

            RuleChange? change = response.Data is { Length: > 0 } json
                ? JsonSerializer.Deserialize(json, IpcJsonContext.Default.RuleChange)
                : null;

            if (change is null) failure("The window manager sent an answer that could not be read.");

            return change;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(LogCategory.Ipc, $"{method} failed: {ex.Message}");
            failure($"Could not ask: {ex.Message}");
            return null;
        }
    }

    /// <summary>Reads everything the palette can offer.</summary>
    /// <remarks>
    /// One snapshot rather than nine sequential round trips. The daemon joins the
    /// desktop discovery to its state in one loop turn, so workspaces, focus, bindings
    /// and contexts agree even while the user is switching between them.
    /// </remarks>
    /// <param name="includeUnmanaged">Whether the ordinary window list offers them.</param>
    /// <param name="macros">The user's own named sequences, which come from the config.</param>
    /// <param name="foreground">
    /// The window that had focus when the palette opened, for the row that answers
    /// "why is this one not being managed" before it is asked.
    /// </param>
    /// <param name="configProblems">
    /// How many things are wrong with the palette's own settings, so the command list
    /// can offer to show them. Zero leaves that row out.
    /// </param>
    /// <param name="everyWindow">
    /// Whether the inspect list should hold every window the filter turned down, shape
    /// and all, rather than the ones worth listing by default. Asked for by a row in
    /// that list, and forgotten when the palette closes.
    /// </param>
    /// <param name="prefixes">
    /// The prefix table in force, so the help list shows the characters the user
    /// actually has rather than the stock ones. Null is the stock table.
    /// </param>
    public async Task<PaletteSources> ReadAsync(
        bool includeUnmanaged,
        IReadOnlyList<PaletteMacro>? macros = null,
        long foreground = 0,
        int configProblems = 0,
        bool everyWindow = false,
        PalettePrefixes? prefixes = null)
    {
        try
        {
            await using IpcClient client = new() { PipeName = PipeName };
            await client.ConnectAsync(TimeSpan.FromSeconds(5), _stopping.Token).ConfigureAwait(false);

            PaletteSnapshot? snapshot = await QueryAsync(client, everyWindow ? "palette-all" : "palette",
                IpcJsonContext.Default.PaletteSnapshot).ConfigureAwait(false);
            if (snapshot is null) return PaletteSources.Offline;
            StateSnapshot state = snapshot.State;
            IReadOnlyList<WindowCandidate> windows = snapshot.Windows;
            IReadOnlyList<WindowCandidate> skipped = everyWindow ? snapshot.Skipped : windows;
            IReadOnlyList<CommandInfo> commands = snapshot.Commands;
            IReadOnlyList<WorkspaceInfo> workspaces = state.Workspaces;
            IReadOnlyList<MonitorInfoDto> monitors = state.Monitors;
            IReadOnlyList<string> layouts = snapshot.Layouts;
            IReadOnlyList<BindingInfo> bindings = snapshot.Bindings;
            IReadOnlyList<ContextReport> contexts = snapshot.Contexts;
            IReadOnlyList<ArrangementInfo> arrangements = snapshot.Arrangements;

            // The focused workspace is what "bring it here" means, and only the
            // workspace list knows which it is. Its monitor is what "near me" means.
            WorkspaceInfo? focused = workspaces.FirstOrDefault(w => w.Focused);
            string? here = focused?.Name;
            string? screen = focused?.Monitor;

            IReadOnlyList<string> names = [.. workspaces.Select(w => w.Name)];
            bool several = monitors.Count > 1;

            // What each workspace is called, for the pickers a prompting action opens.
            // A list reading "3", "\" and "'" is one nobody can choose from; the same
            // list reading "3 - Code" is the whole difference between the feature
            // working and it being a puzzle.
            Dictionary<string, string> labels = new(StringComparer.Ordinal);

            foreach (WorkspaceInfo workspace in workspaces)
                labels[workspace.Name] = workspace.DisplayName;

            var status = new WmStatus(
                state?.Paused ?? false,
                state?.BindingMode,
                state?.Suspended ?? false,
                Connected: true,
                Contexts: state?.Contexts)
            {
                UndoDescription = snapshot.UndoOperation is { } op ? $"Undo {op} on workspace {here}" : null,
                UndoRevision = snapshot.UndoRevision,
            };

            var completions = new CompletionSources(
                names,
                layouts,
                [.. bindings.Where(b => b.Mode is { Length: > 0 }).Select(b => b.Mode!).Distinct()],
                [.. windows.Where(w => w.Scratchpad is { Length: > 0 }).Select(w => w.Scratchpad!).Distinct()],

                // Every way of naming a display that move-workspace --monitor accepts:
                // the names the configuration gives it first, because those are the
                // ones a person chose, then its position.
                [
                    .. monitors.SelectMany(m => m.Names ?? []).Distinct(StringComparer.OrdinalIgnoreCase),
                    .. monitors.Select((_, index) => index.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ],
                [.. contexts.Select(c => c.Name)],
                [.. arrangements.Select(a => a.Name)]);

            // In the light of the contexts just read: a row tied to one is offered
            // only while its condition holds. The read is already made on every
            // context.changed, so the switch flips as the context does.
            IReadOnlyList<PaletteEntry> ownActions =
                PaletteEntries.ForMacros(macros ?? [], completions, labels, status, everything: false);

            // The palette's own verbs and the user's own sequences sit above the window
            // manager's, because somebody who named a thing is looking for the name.
            // The row that lists the actions counts the ones written, not the ones
            // offered: a configuration whose every row is kept back right now still
            // needs the one row that says where they went.
            List<PaletteEntry> everyCommand =
            [
                .. ownActions,
                .. PaletteEntries.ForBuiltins(configProblems, macros?.Count ?? 0),
                .. PaletteEntries.ForCommands(commands, status),
            ];

            return new PaletteSources(
                PaletteEntries.ForWindows(windows, includeUnmanaged, here, names, several, screen),
                everyCommand,
                PaletteEntries.ForWorkspaces(workspaces, several),
                PaletteEntries.ForLayouts(layouts, focused?.Layout),
                PaletteEntries.ForMonitors(monitors),
                PaletteEntries.ForScratchpad(windows, here, names),
                PaletteEntries.ForHelp(snapshot.ContextBindings is { } overlay ? bindings.Concat(overlay) : bindings, prefixes),
                completions,
                status,

                // Deliberately built from the same unfiltered list, ignoring
                // includeUnmanaged. That setting keeps unmanaged windows out of the
                // ordinary list; honouring it here would leave the one mode whose
                // whole purpose is showing them permanently empty.
                PaletteEntries.ForSkipped(skipped, here, names, several, everyWindow),

                here,
                names,
                [.. windows.Select(w => w.Handle)],
                PaletteEntries.ForContext(windows.FirstOrDefault(w => w.Handle == foreground)),
                labels);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(LogCategory.Ipc, $"could not read the window list: {ex.Message}");

            // Marked offline rather than merely empty. The palette draws the two
            // differently, because a window manager that has died and one that is
            // still starting up produce an identical empty list and want opposite
            // advice.
            return PaletteSources.Offline;
        }
    }

    private async Task<T?> QueryAsync<T>(
        IpcClient client, string what, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> shape)
    {
        IpcResponse response = await client.SendAsync("query", what, _stopping.Token).ConfigureAwait(false);

        if (!response.Ok || response.Data is null)
        {
            Log.Warn(LogCategory.Ipc, $"query {what} failed: {response.Error}");
            return default;
        }

        return JsonSerializer.Deserialize(response.Data, shape);
    }

    /// <summary>
    /// The event stream, reconnecting for as long as the process runs; see
    /// <see cref="EventPump"/>. A palette that stops working because the window
    /// manager was restarted is a palette that has to be restarted too, and nobody
    /// will know to.
    /// </summary>
    private EventPump BuildPump() => new(Topics)
    {
        ProgramName = "dalil",
        PipeName = PipeName,
        ConnectTimeout = TimeSpan.FromSeconds(5),

        // The subscription is in place, which is all a read needs - and the read
        // happening after the subscription rather than before it means nothing that
        // happens between the two is missed.
        Subscribed = (_, _) =>
        {
            Connected?.Invoke();
            return Task.CompletedTask;
        },

        Event = (_, raised, _) =>
        {
            Dispatch(raised);
            return Task.CompletedTask;
        },
    };

    private void Dispatch(IpcEvent raised)
    {
        switch (raised.Topic)
        {
            case IpcProtocol.ResyncTopic:
                Resync?.Invoke();
                Stale?.Invoke();
                break;
            case "window.unmanaged":
                try
                {
                    if (JsonSerializer.Deserialize(raised.Data, IpcJsonContext.Default.WindowInfo) is { } removed)
                        Unmanaged?.Invoke(removed.Handle);
                }
                catch (JsonException) { }
                Stale?.Invoke();
                break;
            case IpcProtocol.SignalTopic:
                if (SignalPayload.Parse(raised.Data) is { } signal) Signalled?.Invoke(new SignalRaised(signal.Name, signal.Arguments));
                break;

            case IpcProtocol.ShutdownTopic:
            {
                // Said out loud either way, because what happens next can look like
                // nothing: after a plain exit the palette stays - deliberately, it
                // reconnects when the window manager is back, and a restarted window
                // manager without a palette is the thing this avoids - and a log with
                // no line here read as an event that never arrived. After exit-all it
                // goes, and the line says which was asked.
                bool everything = ShutdownNotice.IsForEveryone(raised.Data);

                Log.Info(LogCategory.Ipc, everything
                    ? "the window manager is shutting down and asked everything to go with it; the palette leaves"
                    : "the window manager is shutting down; the palette stays and reconnects when it returns");

                ShuttingDown?.Invoke(everything);
                break;
            }

            case "config.reloaded":
                // A reload the window manager refused is not followed. The palette
                // already keeps itself when its own section has errors; this is the
                // same rule for a mistake anywhere else in the file, which the palette's
                // loader cannot see and which used to leave it re-reading a file the
                // window manager would not - running on settings the window manager was
                // not, and the only one who did not know.
                if (!ConfigReloadNotice.Parse(raised.Data).Accepted)
                {
                    Log.Info(LogCategory.Config, "the window manager refused the saved file and kept its configuration; so does the palette");
                    break;
                }

                Reloaded?.Invoke();
                break;

            default:
                Stale?.Invoke();
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);

        if (_pump is { } pump) await pump.DisposeAsync().ConfigureAwait(false);

        _stopping.Dispose();
    }
}

/// <summary>Everything the palette can offer, by mode.</summary>
/// <param name="Windows">Every window on the desktop.</param>
/// <param name="Commands">The user's macros, the palette's own verbs, then the manager's.</param>
/// <param name="Workspaces">Every workspace.</param>
/// <param name="Layouts">Every layout, with the one in use marked.</param>
/// <param name="Monitors">The displays, and what each is showing.</param>
/// <param name="Scratchpad">Windows put away, by slot.</param>
/// <param name="Help">The keys, the prefixes, and the user's own bindings.</param>
/// <param name="Completions">Values the command arguments can be completed from.</param>
/// <param name="Status">What the window manager is currently doing.</param>
/// <param name="Skipped">Windows Shubbak is not managing, and why not.</param>
/// <param name="FocusedWorkspace">Where "bring it here" means, for the bulk actions.</param>
/// <param name="WorkspaceNames">Everywhere a marked window could be sent.</param>
/// <param name="WindowHandles">
/// Every window that was reported, so their icons can be worked out on the background
/// thread this was read on rather than during a paint.
/// </param>
/// <param name="Context">
/// The row that answers a question before it is asked, or empty when there is nothing
/// worth saying.
/// </param>
/// <param name="WorkspaceLabels">
/// What each workspace is called, keyed by its name, for the pickers a prompting
/// action opens. A choice reading <c>\</c> is not one anybody can make.
/// </param>
public sealed record PaletteSources(
    IReadOnlyList<PaletteEntry> Windows,
    IReadOnlyList<PaletteEntry> Commands,
    IReadOnlyList<PaletteEntry> Workspaces,
    IReadOnlyList<PaletteEntry> Layouts,
    IReadOnlyList<PaletteEntry> Monitors,
    IReadOnlyList<PaletteEntry> Scratchpad,
    IReadOnlyList<PaletteEntry> Help,
    CompletionSources Completions,
    WmStatus Status,
    IReadOnlyList<PaletteEntry>? Skipped = null,
    string? FocusedWorkspace = null,
    IReadOnlyList<string>? WorkspaceNames = null,
    IReadOnlyList<long>? WindowHandles = null,
    IReadOnlyList<PaletteEntry>? Context = null,
    IReadOnlyDictionary<string, string>? WorkspaceLabels = null)
{
    /// <summary>
    /// Before anything has been read.
    /// </summary>
    /// <remarks>
    /// Help is built rather than fetched even here, so the one mode that explains the
    /// palette works before the first query lands and keeps working when the window
    /// manager is not running at all - which is exactly when somebody wants an
    /// explanation.
    /// </remarks>
    public static PaletteSources Empty { get; } = new(
        [], [], [], [], [], [], PaletteEntries.ForHelp(), CompletionSources.None, WmStatus.Unknown);

    /// <summary>After a read that could not reach the window manager.</summary>
    /// <remarks>
    /// Distinct from <see cref="Empty"/> only in its status, and that difference is the
    /// whole point: it is what lets the palette say "can't reach the window manager"
    /// rather than "the window manager may still be starting up", which was its advice
    /// for a daemon that had been dead for an hour.
    /// </remarks>
    public static PaletteSources Offline { get; } = new(
        [], [], [], [], [], [], PaletteEntries.ForHelp(), CompletionSources.None, WmStatus.Offline);

    /// <summary>The rows for one mode.</summary>
    public IReadOnlyList<PaletteEntry> For(PaletteMode mode) => mode switch
    {
        PaletteMode.Commands => Commands,
        PaletteMode.Workspaces => Workspaces,
        PaletteMode.Layouts => Layouts,
        PaletteMode.Monitors => Monitors,
        PaletteMode.Scratchpad => Scratchpad,
        PaletteMode.Help => Help,
        PaletteMode.Inspect => Skipped ?? [],
        _ => Windows,
    };
}
