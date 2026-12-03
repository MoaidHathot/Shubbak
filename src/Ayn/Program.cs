using Ayn.Core;
using Shubbak.Companion;
using Shubbak.Config;
using Shubbak.Core.Diagnostics;
using Shubbak.Ipc;
using Shubbak.Native;

namespace Ayn;

/// <summary>
/// Ayn: watches the camera and the microphone, and tells the window manager.
/// </summary>
/// <remarks>
/// <para>
/// Started from the user's <c>startup-command</c>, like the bar and the palette.
/// Shubbak does not launch it and does not know it exists: the file declares a
/// context called <c>camera</c> with no conditions, and this is whatever happens to
/// set it.
/// </para>
/// <para>
/// One thread, no message loop. It sleeps on a handful of events - the registry
/// changed, the window manager left, the file was reloaded, somebody asked it to stop
/// - and wakes to do a few hundred microseconds of work. Between wakes it holds no
/// timer, unless a change is waiting out its settle time, in which case it sleeps
/// exactly that long.
/// </para>
/// </remarks>
internal static class Program
{
    private static readonly CompanionIdentity Identity = new(
        Name: "ayn",
        Noun: "a watcher",
        Usage: UsageText,
        HasWindow: false);

    private static string? s_configPath;

    private static int Main(string[] args) =>
        CompanionBootstrap.Run(args, Identity, Start, preflight: Preflight);

    /// <summary>
    /// <c>--report</c>: what Windows says right now, and nothing else. For a person
    /// wondering why a meeting was or was not noticed: this is the same reading the
    /// watcher acts on.
    /// </summary>
    /// <remarks>
    /// Before the single-instance lock, because it runs beside a watcher that is
    /// already running - and with no log file, because opening the file would truncate
    /// the one that watcher is writing to.
    /// </remarks>
    private static int? Preflight(CompanionContext context)
    {
        if (!Arguments.Has(context.Args, "--report")) return null;

        s_configPath = context.ConfigPath;
        CompanionBootstrap.ConfigureLogging(context, Identity, toFile: false);
        ConsoleHost.Ensure();
        return Report();
    }

    private static int Start(CompanionContext context)
    {
        s_configPath = context.ConfigPath;

        AynConfig config = LoadConfig();

        if (!config.WatchesAnything)
        {
            Log.Info(LogCategory.Wm, "every fact is turned off in the ayn section; nothing to watch");
            ConsoleHost.Ensure();
            Console.Error.WriteLine("ayn: the ayn section turns off every fact; nothing to watch.");
            return 0;
        }

        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, IpcProtocol.StopEventNameFor("ayn"));

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };

        // Each source is opened only if a fact needs it: a file that says
        // `microphone { muted #false }` never touches Core Audio until a signal asks,
        // and one that says nothing about the screen never opens its key.
        using var store = new RegistryConsentStore([.. DeviceKinds.All.Where(config.Watches)]);

        if (config.NeedsConsentStore && store.Count == 0)
        {
            Log.Error(LogCategory.Wm, "the consent store could not be opened under either hive; there is nothing to watch");
            ConsoleHost.Ensure();
            Console.Error.WriteLine("ayn: the consent store could not be opened; is this Windows 10 1903 or later?");
            return 1;
        }

        using var endpoint = new AudioEndpoint { WatchSpeaker = config.NeedsSpeakerEndpoint };

        if ((config.NeedsAudioEndpoint || config.NeedsSpeakerEndpoint) && !endpoint.Open())
            Log.Warn(LogCategory.Wm, "Core Audio is not available; no mute will be reported");

        using var power = new PowerWatch();
        if (config.NeedsPower) power.Open();

        using var theme = new ThemeWatch();
        if (config.NeedsTheme) theme.Open();

        var connection = new WmConnection();
        connection.Start();

        Log.Info(LogCategory.Wm,
            $"ayn is watching {Describe(config)}; " +
            $"a change of use is believed after {config.EffectiveSettle.TotalMilliseconds:F0} ms, everything else at once" +
            (config.Renew is { } renew ? $"; holds renewed every {renew.TotalSeconds:F0} s" : string.Empty));

        try
        {
            Run(config, new Sources(store, endpoint, power, theme), connection, stop);
        }
        finally
        {
            connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Log.Info(LogCategory.Wm, "ayn stopped");
        }

        return 0;
    }

    /// <summary>
    /// The loop: sleep until something happens, tell the provider, send what is due.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything that can wake it is a handle: a stop request, the window manager
    /// leaving - alone, or taking everything with it - a reload, a signal, the
    /// microphone's mute or default device changing, and one event per watched
    /// registry key. Between wakes it waits with no timeout, unless a change is
    /// waiting out its settle time or the window manager is unreachable with
    /// something to say, in which case it waits exactly that long. No thread of ours
    /// spins, and no timer ticks.
    /// </para>
    /// <para>
    /// The registry is re-armed before it is read, or a change landing between the two
    /// would be missed until the next one. The provider is asked what is due after
    /// every wake, including a wake for nothing - a timeout - since a timeout is
    /// precisely a settle time expiring.
    /// </para>
    /// </remarks>
    /// <summary>Everything the desk is read from, so a reading is one call wherever it is taken.</summary>
    private sealed record Sources(RegistryConsentStore Store, AudioEndpoint Endpoint, PowerWatch Power, ThemeWatch Theme)
    {
        public ReadingCache Readings { get; } = new(Store,
            () => (Endpoint.IsMuted(), Endpoint.IsSpeakerMuted(), Endpoint.MicrophoneName, Endpoint.SpeakerName),
            () => Power.IsOpen ? Power.Read() : null, () => Theme.IsOpen ? Theme.IsDark() : null);
    }

    private static void Run(AynConfig config, Sources sources, WmConnection connection, WaitHandle stop)
    {
        var provider = new Provider(config);
        var values = new ValuePublisher(config);
        RegistryConsentStore store = sources.Store;
        AudioEndpoint endpoint = sources.Endpoint;

        const int StopIndex = 0;
        const int DismissedIndex = 1;
        const int LostIndex = 2;
        const int FoundIndex = 3;
        const int ReloadedIndex = 4;
        const int SignalledIndex = 5;
        const int AudioIndex = 6;
        const int PowerIndex = 7;
        const int ThemeIndex = 8;
        const int FirstRegistryIndex = 9;

        // Dismissed sits before Lost on purpose. WaitAny answers with the lowest
        // index that is set, and exit-all raises both within a moment of each other -
        // the notice, then the pipe closing behind it - so the order decides whether
        // the watcher leaves or reconnects to nothing.
        // Rebuilt after a reload, since a reload may start watching a device and a
        // device is one event per hive. The fixed handles keep their indices; the
        // registry's events are whatever the store has now.
        WaitHandle[] Handles() =>
        [
            stop, connection.Dismissed, connection.Lost, connection.Found, connection.Reloaded, connection.Signalled,
            AudioEndpoint.Changed, sources.Power.Changed, sources.Theme.Changed,
            .. store.Changed,
        ];

        WaitHandle[] handles = Handles();

        store.Arm();
        Observe(provider, values, sources.Readings.Read(ReadingParts.All), Environment.TickCount64);

        // While the window manager cannot be reached and there is something to tell it,
        // try again about once a second; otherwise sleep until the registry speaks.
        TimeSpan retry = TimeSpan.FromSeconds(1);
        bool retrying = false;

        while (true)
        {
            long now = Environment.TickCount64;

            retrying = Flush(provider, connection, now);

            // The values after the facts, and not at all on a pass that has already
            // found nobody to send to; a second look for the pipe would find the same.
            if (!retrying) retrying = FlushValues(values, connection);

            TimeSpan wait = Provider.NextWait(retrying, provider.Pending(now), retry);

            int woke = WaitHandle.WaitAny(handles, wait);
            now = Environment.TickCount64;

            switch (woke)
            {
                case StopIndex:
                    return;

                case DismissedIndex:
                    // exit-all: the user is done with Shubbak, not restarting it. The
                    // leases go with the connection, which Main closes on the way out.
                    return;

                case LostIndex:
                    // Every lease died with the connection that held it. Nothing is
                    // asserted any more; the next flush holds again whatever is still
                    // in use, on the window manager that comes back - and says every
                    // value again, since the one that comes back has heard none.
                    Log.Info(LogCategory.Ipc, "the window manager went away; holding nothing until it is back");
                    provider.Forget();
                    values.Forget();
                    break;

                case FoundIndex:
                    // The window manager is back, or here for the first time. Nothing to
                    // do but go round: the flush at the top of the loop sends whatever
                    // is due, which after a loss is everything that is still true.
                    break;

                case ReloadedIndex:
                    if (Reconfigure(provider, values, connection, sources)) handles = Handles();
                    Observe(provider, values, sources.Readings.Read(ReadingParts.All), now);
                    break;

                case SignalledIndex:
                    // Somebody asked for the mute to change. Done, not observed: the
                    // endpoint answers with its own change notification, which is the
                    // next wake, and the provider learns the new state from that - so
                    // a request and a change made in the Sound settings take the same
                    // path and there is one copy of the truth.
                    while (connection.Requests.TryDequeue(out SignalRequest? request))
                        Act(request, endpoint);

                    // Or asked for the values again: a bar that has just connected. The
                    // next flush, at the top of the loop, says them all.
                    if (connection.TakeAnnounceRequested()) values.Forget();
                    break;

                case WaitHandle.WaitTimeout:
                    break;

                default:
                    // Coalesce simultaneously pending source notifications, but never
                    // consume stop/IPC signals here. Re-arm before taking the reading.
                    ReadingParts parts = 0;
                    for (int i = AudioIndex; i < handles.Length; i++)
                    {
                        if (i != woke && !handles[i].WaitOne(0)) continue;
                        if (i == AudioIndex)
                        {
                            if (AudioEndpoint.TakeDefaultDeviceChanged())
                            {
                                Log.Info(LogCategory.Wm, "the audio devices changed; asking the defaults again");
                                endpoint.Resolve();
                            }
                            parts |= ReadingParts.Audio;
                        }
                        else if (i == PowerIndex) parts |= ReadingParts.Power;
                        else if (i == ThemeIndex) { sources.Theme.Arm(); parts |= ReadingParts.Theme; }
                        else
                        {
                            int index = i - FirstRegistryIndex;
                            store.Arm(index);
                            parts |= store.DeviceAt(index) switch
                            {
                                DeviceKind.Camera => ReadingParts.Camera,
                                DeviceKind.Microphone => ReadingParts.Microphone,
                                DeviceKind.Screen => ReadingParts.Screen,
                                _ => throw new InvalidOperationException("Unknown consent source."),
                            };
                        }
                    }
                    Observe(provider, values, sources.Readings.Read(parts), now);
                    break;
            }
        }
    }

    /// <summary>One reading, told to both: the facts and the values are read from the same moment.</summary>
    private static void Observe(Provider provider, ValuePublisher values, Reading reading, long now)
    {
        provider.Observe(reading, now);
        values.Observe(reading);
    }

    /// <summary>Does what a signal asked: mutes, unmutes or flips the microphone or the speaker.</summary>
    /// <remarks>
    /// Core Audio is opened here if the file never asked for the mute to be reported.
    /// The fact and the action are two different things: <c>microphone { muted #false }</c>
    /// says the bar does not want a muted pill, not that the bar's mute button should
    /// stop working, and a person who pressed it has asked for the one thing that
    /// justifies touching Core Audio in a file that said not to. The speaker is
    /// followed from the first signal about it, for the same reason.
    /// </remarks>
    private static void Act(SignalRequest request, AudioEndpoint endpoint)
    {
        bool speaker = request.Subject == "speaker";

        if (speaker && !endpoint.WatchSpeaker)
        {
            endpoint.WatchSpeaker = true;
            if (endpoint.IsOpen) endpoint.Resolve();
        }

        if (!endpoint.IsOpen && !endpoint.Open())
        {
            Log.Warn(LogCategory.Wm, $"signal {request.Subject} {request.Verb}: Core Audio is not available");
            return;
        }

        if (speaker ? !endpoint.HasSpeaker : !endpoint.HasDevice)
        {
            Log.Warn(LogCategory.Wm, $"signal {request.Subject} {request.Verb}: there is no {request.Subject} to act on");
            return;
        }

        bool? muted = speaker ? endpoint.IsSpeakerMuted() : endpoint.IsMuted();

        bool wanted = request.Verb switch
        {
            "mute" => true,
            "unmute" => false,
            _ => muted != true,
        };

        if (muted == wanted)
        {
            Log.Debug(LogCategory.Wm, $"signal {request.Subject} {request.Verb}: already {(wanted ? "muted" : "unmuted")}");
            return;
        }

        if (speaker ? endpoint.SetSpeakerMuted(wanted) : endpoint.SetMuted(wanted))
            Log.Info(LogCategory.Wm, $"signal {request.Subject} {request.Verb}: {request.Subject} {(wanted ? "muted" : "unmuted")}");
    }

    /// <summary>Sends everything due. True if something could not be sent and should be retried.</summary>
    private static bool Flush(Provider provider, WmConnection connection, long now)
    {
        foreach (ProviderAction action in provider.Due(now))
        {
            SendOutcome outcome = connection.Send(action.Command);
            provider.Sent(action, outcome);

            switch (outcome)
            {
                case SendOutcome.Accepted:
                    Log.Info(LogCategory.Wm, $"{action.Because}: {action.Command}");
                    break;

                case SendOutcome.Refused:
                    // Logged by the connection, once. The provider does not ask again
                    // until a reload or a reconnect, which are the two things that can
                    // change the answer.
                    break;

                case SendOutcome.Unreachable:
                    return true;
            }
        }

        return false;
    }

    /// <summary>Sends every value that changed, or every value after a <c>Forget</c>. True if the window manager could not be reached.</summary>
    /// <remarks>
    /// A refusal is logged by the connection, once per distinct message, and not
    /// retried by the publisher: the same words would be refused the same way. It
    /// cannot happen for a well-formed signal, so one is a bug here rather than a
    /// state of the desk.
    /// </remarks>
    private static bool FlushValues(ValuePublisher values, WmConnection connection)
    {
        foreach (ValueAction action in values.Due())
        {
            SendOutcome outcome = connection.Send(action.Command);
            values.Sent(action, outcome);

            switch (outcome)
            {
                case SendOutcome.Accepted:
                    Log.Info(LogCategory.Wm, $"{action.Value.Wire()}: {action.Command}");
                    break;

                case SendOutcome.Unreachable:
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The file was reloaded: re-read the section, release what is no longer wanted
    /// under its old name, and open the sources the new settings need.
    /// </summary>
    /// <remarks>
    /// Core Audio is opened if the mute is newly asked for, and left open if it is not:
    /// the callbacks cost nothing while idle, and the mute <em>signal</em> still needs
    /// it whatever the file says about the mute <em>fact</em>. The reading that follows
    /// in the caller is what turns a newly opened endpoint into a reported fact.
    /// </remarks>
    /// <returns>Whether the store watches a device it did not before, so the loop re-reads its handles.</returns>
    private static bool Reconfigure(Provider provider, ValuePublisher values, WmConnection connection, Sources sources)
    {
        AynConfig config = LoadConfig();

        foreach (ProviderAction release in provider.Reconfigure(config))
        {
            SendOutcome outcome = connection.Send(release.Command);
            provider.Sent(release, outcome);

            if (outcome == SendOutcome.Accepted)
                Log.Info(LogCategory.Wm, $"{release.Because}: {release.Command}");
        }

        // A value the new file no longer names, or names differently, is cleared under
        // its old name so no bar goes on showing the last number it heard.
        foreach (ValueAction cleared in values.Reconfigure(config))
        {
            SendOutcome outcome = connection.Send(cleared.Command);
            values.Sent(cleared, outcome);

            if (outcome == SendOutcome.Accepted)
                Log.Info(LogCategory.Wm, $"{cleared.Value.Wire()} is no longer published as \"{cleared.Signal}\": {cleared.Command}");
        }

        AudioEndpoint endpoint = sources.Endpoint;

        if (config.NeedsSpeakerEndpoint && !endpoint.WatchSpeaker)
        {
            endpoint.WatchSpeaker = true;
            if (endpoint.IsOpen) endpoint.Resolve();
        }

        if ((config.NeedsAudioEndpoint || config.NeedsSpeakerEndpoint) && !endpoint.IsOpen && !endpoint.Open())
            Log.Warn(LogCategory.Wm, "Core Audio is not available; no mute will be reported");

        // Opened when newly asked for and left open otherwise, like Core Audio: a
        // registration that nobody reads costs nothing.
        if (config.NeedsPower && !sources.Power.IsOpen) sources.Power.Open();
        if (config.NeedsTheme && !sources.Theme.IsOpen) sources.Theme.Open();

        // A device newly watched gets its keys opened and armed now; the store used
        // to be built once for the devices the file named at startup, and a reload
        // that added one was told to restart.
        bool devicesAdded = false;

        foreach (DeviceKind device in DeviceKinds.All)
        {
            if (!config.Watches(device) || sources.Store.Devices.Contains(device)) continue;

            if (sources.Store.Watch(device))
            {
                devicesAdded = true;
                Log.Info(LogCategory.Config, $"now watching the {device.Word()}");
            }
        }

        // The holds under any new names follow from the next flush, which the caller
        // runs at the top of the loop.
        Log.Info(LogCategory.Config, $"reloaded; watching {Describe(config)}");

        return devicesAdded;
    }

    private static AynConfig LoadConfig()
    {
        try
        {
            ConfigLocation location = ConfigPathResolver.Resolve(s_configPath);

            if (!location.Found || location.Path is not { } path) return new AynConfig();

            AynConfigLoad load = s_configCache.Read(path);
            ConfigDiagnostics.Report(load.Diagnostics, path, "the watcher's settings");

            // The parser's complaint is the window manager's to report; this is the one
            // line the watcher owes for running on defaults while the file is broken.
            if (load.SyntaxErrors)
                Log.Warn(LogCategory.Config, $"{path} does not parse; the watcher runs on its defaults until it does (shubbak check-config says what is wrong)");

            return load.Config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(LogCategory.Config, $"could not read the configuration: {ex.Message}; using the defaults");
            return new AynConfig();
        }
    }

    private static readonly ConfigurationCache s_configCache = new();

    private static int Report()
    {
        using var store = new RegistryConsentStore();

        if (store.Count == 0)
        {
            Console.Error.WriteLine("ayn: the consent store could not be opened under either hive.");
            return 1;
        }

        foreach (DeviceKind device in DeviceKinds.All)
        {
            IReadOnlyList<ConsentEntry> entries = store.Read(device);
            string[] inUse = [.. entries.Where(e => e.InUse).Select(e => e.App).Distinct(StringComparer.OrdinalIgnoreCase)];

            Console.WriteLine(inUse.Length > 0
                ? $"{device.Word()}: in use by {string.Join(", ", inUse)}"
                : $"{device.Word()}: not in use ({entries.Count} program(s) have used it)");

            // The two times behind each verdict, for the one question a report is
            // usually asked: why does the watcher think this program still has the
            // device? A start with no stop from a program that crashed weeks ago reads
            // as "in use" here exactly as it does in the Settings app, and the date says
            // so.
            foreach (ConsentEntry entry in entries.OrderByDescending(e => e.Started))
            {
                Console.WriteLine(
                    $"  {(entry.InUse ? "open  " : "closed")}  {entry.App,-40}  " +
                    $"opened {Describe(entry.Started)}  closed {Describe(entry.Stopped)}");
            }
        }

        using var endpoint = new AudioEndpoint { WatchSpeaker = true };

        if (!endpoint.Open())
        {
            Console.WriteLine("microphone mute: Core Audio is not available");
        }
        else
        {
            Console.WriteLine(endpoint.IsMuted() switch
            {
                true => "microphone mute: muted",
                false => "microphone mute: not muted",
                null => "microphone mute: no microphone",
            });

            Console.WriteLine(endpoint.IsSpeakerMuted() switch
            {
                true => "speaker mute: muted",
                false => "speaker mute: not muted",
                null => "speaker mute: no speaker",
            });

            // The names a `device` rule matches against, spelled as Windows spells them.
            Console.WriteLine($"microphone device: {(endpoint.MicrophoneName is { } microphone ? $"\"{microphone}\"" : "none")}");
            Console.WriteLine($"speaker device: {(endpoint.SpeakerName is { } speaker ? $"\"{speaker}\"" : "none")}");
        }

        using var power = new PowerWatch();

        if (power.Open())
        {
            // The registration answers with the current values a moment later; give
            // them that moment so the report says what the watcher would.
            power.Changed.WaitOne(TimeSpan.FromMilliseconds(250));
            PowerReading reading = power.Read();

            Console.WriteLine(
                $"power: {(reading.OnBattery ? "on battery" : "on the mains")}, " +
                $"battery {(reading.BatteryPercent is { } percent ? $"{percent}%" : "none")}, " +
                $"lid {(reading.LidClosed ? "closed" : "open")}, user {(reading.UserAway ? "away" : "present")}");
        }
        else
        {
            Console.WriteLine("power: no notifications could be registered");
        }

        using var theme = new ThemeWatch();

        Console.WriteLine(theme.Open()
            ? theme.IsDark() switch { true => "theme: dark", false => "theme: light", null => "theme: not set" }
            : "theme: the Personalize key could not be opened");

        return 0;
    }

    internal static string Describe(AynConfig config)
    {
        List<string> parts = [];

        foreach (Fact fact in FactNames.All)
        {
            if (config.ContextFor(fact) is { } context)
                parts.Add(string.Equals(context, fact.Wire(), StringComparison.Ordinal) ? context : $"{fact.Wire()} as \"{context}\"");
        }

        foreach (AppRule rule in config.AppRules)
            parts.Add($"{rule.Device.Word()} by {rule.App} as \"{rule.Context}\"");

        foreach (DeviceRule rule in config.DeviceRules)
            parts.Add($"{(rule.Fact == Fact.SpeakerDevice ? "speaker" : "microphone")} device {rule.Pattern} as \"{rule.Context}\"");

        foreach (Value value in ValueNames.All)
        {
            if (config.SignalFor(value) is { } signal)
                parts.Add($"{value.Wire()} as signal \"{signal}\"");
        }

        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }

    /// <summary>A FILETIME from the consent store as a local date and time, or "never".</summary>
    internal static string Describe(long fileTime)
    {
        if (fileTime <= 0) return "never";

        try
        {
            return DateTime.FromFileTime(fileTime).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return $"0x{fileTime:X}";
        }
    }

    private const string UsageText = """
        Ayn - the watcher for Shubbak

        Ayn watches the desk and holds a context on the window manager for each
        fact while it is true: camera-in-use, microphone-in-use, microphone-muted
        by default, and when the file names them screen-captured, speaker-muted,
        on-battery, battery-low, lid-closed, user-away and dark-theme - or a
        context of its own for one program's use of a device.

        It also answers `signal "ayn" "microphone" "mute" | "unmute" | "toggle-mute"`
        - and the same for "speaker" - from a keybinding, the bar or the palette,
        by flipping the system mute.

        Three readings can be published as words for the bar rather than as
        facts, each as a signal the file names: the battery's percentage
        (`power { battery-percent "battery" }`) and the names of the default
        speaker and microphone (`speaker { device-name "speaker" }`). The bar
        shows one with `source "battery" kind="signal"` and `{{ battery }}`, and
        asks for them again when it connects.

        USAGE
          ayn [options]

        OPTIONS
          --config <path>      Config file. Ayn reads the `ayn` section of the same
                               file Shubbak uses and resolves it the same way,
                               including $XDG_CONFIG_HOME.
          --log-level <level>  trace | debug | info | warn | error | none
          --log-file [path]    Write the log to a file of your choosing.
          --quiet              Do not write to the console.
          --report             Print what Windows says about each device now, and exit.
          --version            Print the version and exit.
          --help               Show this message.

        `shubbak ayn-exit` stops a running watcher.
        """;
}
