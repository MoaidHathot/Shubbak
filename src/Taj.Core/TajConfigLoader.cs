using Shubbak.Config;
using Shubbak.Config.Kdl;
using Shubbak.Core.Diagnostics;
using Shubbak.Core.Rendering;
using Shubbak.Ui.Layout;
using Taj.Core.Sources;
using Taj.Core.Widgets;

namespace Taj.Core;

/// <summary>Everything Taj needs to run.</summary>
/// <param name="Profiles">Bar profiles by name.</param>
/// <param name="Rules">Which profile to use when.</param>
/// <param name="Default">Profile used when no rule matches.</param>
/// <param name="Sources">Sources to create.</param>
public sealed record TajConfig(
    IReadOnlyDictionary<string, BarProfile> Profiles,
    IReadOnlyList<BarRule> Rules,
    BarProfile Default,
    IReadOnlyList<SourceSpec> Sources)
{
    /// <summary>How long the bar waits for a window manager it has lost, by default.</summary>
    public static readonly TimeSpan DefaultWindowManagerTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long to keep waiting for the window manager after losing it, or null to
    /// wait for ever.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only ever counted once the bar has connected at least one time. A bar that has
    /// never reached a window manager waits indefinitely, because it is usually
    /// launched by the window manager's own startup command and can win the race.
    /// </para>
    /// <para>
    /// If the window manager comes back inside the window the bar reconnects and the
    /// clock resets, so restarting the daemon does not cost you the bar.
    /// </para>
    /// </remarks>
    public TimeSpan? WindowManagerTimeout { get; init; } = DefaultWindowManagerTimeout;

    /// <summary>
    /// Whether every size in the bar's configuration is a device-independent pixel,
    /// scaled to each display's DPI, rather than a raw pixel.
    /// </summary>
    /// <remarks>
    /// On, because it is what the documentation always said and what a configuration
    /// written once and used on two displays needs: <c>height 34</c> should be the same
    /// height on a 4K display beside a 1080p one. Off - <c>bar { dpi-scaling #false }</c> -
    /// is for a file whose numbers were tuned in raw pixels on a scaled display before
    /// this existed, and would otherwise grow by the scale factor.
    /// </remarks>
    public bool DpiScaling { get; init; } = true;
}

/// <summary>A source declared in config.</summary>
/// <param name="Name">Name templates refer to.</param>
/// <param name="Kind">time, command, keyboard or signal.</param>
/// <param name="Argument">
/// Format string for a clock, command line for a program, or the signal's name for a
/// signal source.
/// </param>
/// <param name="Interval">How often to poll, for pull sources.</param>
/// <param name="TimeZone">Timezone id for a clock, or null for local time.</param>
public sealed record SourceSpec(
    string Name, string Kind, string Argument, TimeSpan Interval, string? TimeZone = null)
{
    /// <summary>For a clock, the BCP 47 name of the culture its day and month names come from.</summary>
    public string? Culture { get; init; }

    /// <summary>
    /// Whether the file wrote an interval, as opposed to the default being in force.
    /// Decides what a <c>command</c> source is: a program run on that schedule, or one
    /// kept running.
    /// </summary>
    public bool IntervalWasWritten { get; init; }

    /// <summary>
    /// How many readings to keep as <c>&lt;name&gt;.history</c>, or null to keep none.
    /// What a sparkline reads; see <see cref="HistorySource"/>.
    /// </summary>
    public int? History { get; init; }
}

/// <summary>
/// Reads Taj's section of the Shubbak config.
/// </summary>
/// <remarks>
/// Same file and same parser as the window manager, so there is one config to learn,
/// one place to look, and one set of diagnostics. Splitting the bar into its own file
/// and format is exactly what makes Zebar feel like a separate product bolted on to
/// GlazeWM.
/// </remarks>
public static class TajConfigLoader
{
    /// <summary>Loads Taj's config, falling back to a sensible default bar.</summary>
    public static (TajConfig Config, IReadOnlyList<Diagnostic> Diagnostics) Load(string source) => Load(KdlParser.Parse(source));

    public static (TajConfig Config, IReadOnlyList<Diagnostic> Diagnostics) Load(KdlParseResult parsed)
    {
        List<Diagnostic> diagnostics = [];
        diagnostics.AddRange(parsed.Diagnostics);

        KdlNode? bar = parsed.Document.Node("bar");

        if (parsed.HasErrors || bar is null) return (CreateDefault(), diagnostics);

        WarnAboutUnknown(bar, KnownBarKeys, "setting in 'bar'", "TAJ0013", diagnostics);

        Dictionary<string, BarProfile> profiles = new(StringComparer.OrdinalIgnoreCase);

        // Declared sources are collected first, then the built-ins fill in whatever
        // was not named. The other order silently discards the user's version: the
        // model registers by name and keeps the first, so declaring `clock` with a
        // date in it changed nothing and gave no reason why.
        List<SourceSpec> sources = [];
        HashSet<string> declared = new(StringComparer.OrdinalIgnoreCase);

        foreach (KdlNode node in bar.ChildrenNamed("source"))
        {
            if (ParseSource(node, diagnostics) is not { } spec) continue;

            if (!declared.Add(spec.Name))
            {
                diagnostics.Add(Diagnostic.Warning(
                    "TAJ0006",
                    $"Source '{spec.Name}' is declared more than once.",
                    node.Span,
                    "The first declaration is used. Remove the duplicate, or rename it."));

                continue;
            }

            sources.Add(spec);
        }

        foreach (SourceSpec builtin in DefaultSources())
            if (!declared.Contains(builtin.Name)) sources.Add(builtin);

        // Typography is baked into each widget at parse time, so it is not on
        // BarProfile to be read back. Carried alongside instead, or a profile that
        // extends another would silently fall back to the built-in defaults - which
        // is what made a variant render in a smaller font than the one it inherited
        // from, for no reason visible in the config.
        Dictionary<string, ProfileText> text = new(StringComparer.OrdinalIgnoreCase);

        foreach (KdlNode node in bar.ChildrenNamed("profile"))
        {
            BarProfile? profile = ParseProfile(node, profiles, text, diagnostics);
            if (profile is not null) profiles[profile.Name] = profile;
        }

        if (profiles.Count == 0)
        {
            TajConfig fallback = CreateDefault();
            profiles = new Dictionary<string, BarProfile>(fallback.Profiles, StringComparer.OrdinalIgnoreCase);
        }

        FitSparklinesToTheirHistories(profiles.Values, sources, bar, diagnostics);

        List<BarRule> rules = [];

        // The names the other half of the file declares, so a rule that matches on a
        // context nobody declared can be said to be one - the same check the window
        // manager's loader makes for a `context` command, from the same document. Read
        // as names only: the bar has no use for what a context does, and parsing that
        // here would mean two loaders disagreeing about one section.
        List<string> declaredContexts = DeclaredContexts(parsed.Document);

        foreach (KdlNode node in bar.ChildrenNamed("rule"))
        {
            string? profileName = SettingText(node, "use") ?? node.Argument(0)?.AsString();

            if (profileName is null)
            {
                diagnostics.Add(Diagnostic.Error(
                    "TAJ0001", "A bar rule must name a profile.", node.Span,
                    "Write rule use=\"presentation\" workspace=\"\\\\\"."));
                continue;
            }

            if (!profiles.ContainsKey(profileName))
            {
                diagnostics.Add(Diagnostic.Error(
                    "TAJ0002",
                    $"Bar rule references profile '{profileName}', which is not defined.",
                    node.Span));
                continue;
            }

            WarnAboutUnknown(node, KnownBarRuleKeys, "setting on a bar rule", "TAJ0019", diagnostics);

            // A number is a position in the window manager's monitor list; anything
            // else is a name the window manager's configuration gives a display, and
            // the same word means the same screen in both halves of the file. A quoted
            // number is still a position - the loader for the other half makes the same
            // call, for the same reason: the value type is not a reliable signal of
            // what was meant.
            int? monitorIndex = null;
            string? monitorName = null;

            if (Setting(node, "monitor") is { } monitor)
            {
                if (monitor.TryAsInt(out int index) ||
                    int.TryParse(monitor.AsString(), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out index))
                {
                    monitorIndex = index;
                }
                else
                {
                    monitorName = monitor.AsString();
                }
            }

            string? context = SettingText(node, "context");

            // A warning, not an error, and the rule is kept: the rule is correct as
            // written and can never match, which is worth saying but not worth losing
            // the bar over. The window manager's loader gives an undeclared name in a
            // `context` command the same treatment.
            if (context is not null &&
                !declaredContexts.Contains(context, StringComparer.OrdinalIgnoreCase))
            {
                diagnostics.Add(Diagnostic.Warning(
                    "TAJ0020",
                    $"Bar rule matches on context '{context}', which the contexts section does not declare; " +
                    "it will never apply.",
                    Setting(node, "context")?.Span ?? node.Span,
                    declaredContexts.Count == 0
                        ? "No contexts are declared. Add a contexts { } section with a context of that name."
                        : Suggestion.Closest(context, declaredContexts) is { } guess
                            ? $"Did you mean '{guess}'?"
                            : $"Declared: {string.Join(", ", declaredContexts)}."));
            }

            rules.Add(new BarRule(
                profileName,
                SettingText(node, "workspace"),
                monitorIndex,
                monitorName,
                context));
        }

        WarnAboutUndeclaredContextSources(bar, declaredContexts, diagnostics);

        BarProfile fallbackProfile =
            profiles.TryGetValue("default", out BarProfile? named) ? named : profiles.Values.First();

        var config = new TajConfig(profiles, rules, fallbackProfile, sources)
        {
            WindowManagerTimeout = ParseWindowManagerTimeout(bar, diagnostics),
            DpiScaling = ParseDpiScaling(bar, diagnostics),
        };

        return (config, diagnostics);
    }

    /// <summary>
    /// Reads <c>window-manager-timeout</c>, in seconds, where zero waits for ever.
    /// </summary>
    private static TimeSpan? ParseWindowManagerTimeout(KdlNode bar, List<Diagnostic> diagnostics)
    {
        if (bar.Child("window-manager-timeout") is not { } node) return TajConfig.DefaultWindowManagerTimeout;

        if (node.Argument(0) is not { } value || !value.TryAsInt(out int seconds))
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0011",
                "'window-manager-timeout' must be a whole number of seconds.",
                node.Span,
                "Write window-manager-timeout 30, or 0 to keep the bar running for ever."));

            return TajConfig.DefaultWindowManagerTimeout;
        }

        if (seconds < 0)
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0012",
                $"'window-manager-timeout' cannot be negative ({seconds}).",
                node.Span,
                "Write 0 to keep the bar running for ever."));

            return TajConfig.DefaultWindowManagerTimeout;
        }

        // Zero is "no timeout" rather than "give up at once". A bar that vanished the
        // instant the window manager hiccupped would be worse than one that lingers.
        return seconds == 0 ? null : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Reads <c>dpi-scaling</c>: on unless the file says <c>#false</c>.</summary>
    private static bool ParseDpiScaling(KdlNode bar, List<Diagnostic> diagnostics)
    {
        KdlValue? value = bar.Child("dpi-scaling")?.Argument(0) ?? bar.Property("dpi-scaling");
        if (value is null) return true;

        if (value.TryAsBool(out bool on)) return on;

        diagnostics.Add(Diagnostic.Warning(
            "TAJ0026",
            $"'dpi-scaling' should be #true or #false, not '{value.AsString()}'; sizes are scaled to each display.",
            value.Span,
            "Write dpi-scaling #false to have every size read as raw pixels."));

        return true;
    }

    private static SourceSpec? ParseSource(KdlNode node, List<Diagnostic> diagnostics)
    {
        string? name = node.Argument(0)?.AsString();

        if (name is null)
        {
            diagnostics.Add(Diagnostic.Error("TAJ0003", "A source must be named.", node.Span));
            return null;
        }

        WarnAboutUnknown(node, KnownSourceKeys, "setting on a source", "TAJ0018", diagnostics);

        string kind = SettingText(node, "kind") ?? "time";

        // A signal source's argument is the signal it listens for, its own name unless
        // said; every other kind's is a format or a command line.
        string argument = kind == "signal"
            ? SettingText(node, "signal") ?? name
            : SettingText(node, "format") ?? SettingText(node, "command") ?? string.Empty;

        int? explicitInterval = SettingInt(node, "interval");
        int intervalMs = explicitInterval ?? 1000;

        // An unknown kind was a warning in the log at startup and nothing at load, so
        // shubbak check-config said a file with kind=\"cmmand\" was fine.
        if (kind is not ("time" or "command" or "keyboard" or "signal"))
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0027",
                $"Source '{name}' has kind=\"{kind}\", which is not one the bar knows; it will produce nothing.",
                Setting(node, "kind")?.Span ?? node.Span,
                Suggestion.Closest(kind, ["time", "command", "keyboard", "signal"]) is { } guess ? $"Did you mean '{guess}'?" : "One of: time, command, keyboard, signal."));
        }

        string? culture = SettingText(node, "culture");

        // Said here, where the file can be pointed at. The source says it again in the
        // log when it runs, for a culture the machine lost between check and run.
        if (culture is { Length: > 0 } && !ClockSource.IsKnownCulture(culture))
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0032",
                $"Source '{name}' has culture=\"{culture}\", which is not a culture this machine knows; the invariant culture is used.",
                Setting(node, "culture")?.Span ?? node.Span,
                "Cultures are BCP 47 names such as en-GB, de-DE or ar-SA."));
        }

        // A command with nothing to run was dropped without a word.
        if (kind == "command" && argument.Length == 0)
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0028",
                $"Source '{name}' is a command with no command= to run; it will produce nothing.",
                node.Span,
                "Write command=\"pwsh -File my-script.ps1\"."));
        }

        // How many readings to keep for a sparkline. Two is the least that draws a
        // line; a thousand is more than any bar is wide.
        int? history = null;

        if (Setting(node, "history") is { } kept)
        {
            if (kept.TryAsInt(out int count) && count is >= 2 and <= 1000)
            {
                history = count;
            }
            else
            {
                string written = kept.AsString();
                string historyName = HistorySource.NameFor(name);

                diagnostics.Add(Diagnostic.Warning(
                    "TAJ0036",
                    $"Source '{name}' has history=\"{written}\", which is not a whole number from 2 to 1000; no history is kept.",
                    kept.Span,
                    $"Write history=60 to keep the last sixty readings as {historyName}."));
            }
        }

        return new SourceSpec(
            name,
            kind,
            argument,
            TimeSpan.FromMilliseconds(intervalMs),
            SettingText(node, "timezone"))
        {
            IntervalWasWritten = explicitInterval is not null,
            Culture = culture,
            History = history,
        };
    }

    /// <summary>
    /// Reads a setting written either as a child node or as a property.
    /// </summary>
    /// <remarks>
    /// <c>height 34</c> and <c>height=34</c> are both natural to write, and the rest
    /// of the config uses the child-node form for block settings - <c>general</c> and
    /// <c>gaps</c> both do. Accepting only one silently ignored the other, which is
    /// how an entire profile's appearance came to be discarded while the config
    /// validated cleanly.
    /// </remarks>
    private static KdlValue? Setting(KdlNode node, string name) =>
        node.Child(name)?.Argument(0) ?? node.Property(name);

    /// <summary>Children of <c>bar</c> the loader understands.</summary>
    private static readonly string[] KnownBarKeys =
        ["source", "profile", "rule", "window-manager-timeout", "dpi-scaling"];

    /// <summary>Settings a <c>profile</c> understands, as a child or a property.</summary>
    private static readonly string[] KnownProfileKeys =
    [
        "extends", "edge", "height", "background", "foreground", "font", "font-size", "padding", "zone",
        "backdrop", "margin", "radius", "border", "inset", "tooltip",
    ];

    /// <summary>What may appear inside a <c>zone</c>: its settings, and the widgets.</summary>
    private static readonly string[] KnownZoneKeys =
    [
        "justify", "grow", "gap", "background", "radius", "border", "padding", "tooltip",
        "workspaces", "spacer", "text", "icon", "sparkline", "meter", "layout", "group",
    ];

    /// <summary>Styling every widget accepts, whatever kind it is.</summary>
    /// <remarks>
    /// Both spellings of colour throughout, because the config is read by people who
    /// write one or the other and being told off for either would be absurd.
    /// </remarks>
    private static readonly string[] CommonWidgetKeys =
        ["id", "font", "font-size", "bold", "italic", "colour", "color", "background", "radius", "min-width", "max-width", "tooltip"];

    private static readonly string[] KnownWorkspacesKeys =
    [
        .. CommonWidgetKeys,
        "active-background", "active-colour", "active-color",
        "focused-background", "focused-colour", "focused-color",
        "empty-colour", "empty-color",
        "hover-background", "hover-colour", "hover-color",
        "hide-empty", "scroll",
    ];

    private static readonly string[] KnownSpacerKeys = [.. CommonWidgetKeys, "width", "grow"];

    private static readonly string[] KnownTextKeys =
        [.. CommonWidgetKeys, .. PointerActions.Keys, "template", "when", "hover-background", "hover-colour", "hover-color", "padding"];

    /// <summary>What an <c>icon</c> widget accepts: where the picture comes from, and how big.</summary>
    private static readonly string[] KnownIconKeys =
        [.. CommonWidgetKeys, .. PointerActions.Keys, "source", "size", "hover-background", "hover-colour", "hover-color"];

    /// <summary>What a <c>sparkline</c> accepts: the list it graphs, the box, the line, the scale.</summary>
    private static readonly string[] KnownSparklineKeys =
    [
        .. CommonWidgetKeys, .. PointerActions.Keys,
        "source", "width", "height", "thickness", "fill", "min", "max", "points", "when", "hover-background",
    ];

    /// <summary>What a <c>meter</c> accepts: the value it shows, its shape, and the range it is a fraction of.</summary>
    private static readonly string[] KnownMeterKeys =
    [
        .. CommonWidgetKeys, .. PointerActions.Keys,
        "source", "shape", "width", "height", "direction", "size", "thickness", "start", "sweep", "min", "max", "when", "hover-background",
    ];

    /// <summary>What a <c>layout</c> widget accepts: the box, the gap, how many panes, and the main pane's colour.</summary>
    private static readonly string[] KnownLayoutKeys =
    [
        .. CommonWidgetKeys, .. PointerActions.Keys,
        "source", "size", "width", "height", "gap", "panes", "min-panes", "main-colour", "main-color", "when", "hover-background",
    ];

    /// <summary>What a <c>when</c> block accepts: what it matches, and what it restates.</summary>
    private static readonly string[] KnownConditionKeys =
        ["value", "not", "above", "below", "of", "font", "font-size", "bold", "italic", "colour", "color", "background"];

    /// <summary>What a <c>group</c> accepts: its own pill and gestures, and the widgets inside it.</summary>
    private static readonly string[] KnownGroupKeys =
    [
        .. CommonWidgetKeys, .. PointerActions.Keys,
        "gap", "padding", "when", "hover-background",
        "text", "icon", "sparkline", "meter", "layout", "spacer", "group",
    ];

    private static readonly string[] KnownSourceKeys =
        ["kind", "format", "command", "interval", "timezone", "culture", "signal", "history"];

    private static readonly string[] KnownBarRuleKeys = ["use", "workspace", "monitor", "context"];

    /// <summary>The widgets of a zone, including those inside its groups, however deep.</summary>
    private static IEnumerable<KdlNode> WidgetNodes(KdlNode container)
    {
        foreach (KdlNode child in container.Children)
        {
            if (KnownKeysFor(child.Name) is null) continue;
            yield return child;

            if (child.Name == "group")
            {
                foreach (KdlNode nested in WidgetNodes(child)) yield return nested;
            }
        }
    }

    /// <summary>Every widget, and every widget inside a group, however deep.</summary>
    private static IEnumerable<IWidget> Flatten(IEnumerable<IWidget> widgets)
    {
        foreach (IWidget widget in widgets)
        {
            yield return widget;

            if (widget is GroupWidget group)
            {
                foreach (IWidget inner in Flatten(group.Children)) yield return inner;
            }
        }
    }

    /// <summary>
    /// Reports a <c>{{ context.x }}</c> or <c>when of="context.x"</c> that names a context
    /// the <c>contexts</c> section does not declare.
    /// </summary>
    /// <remarks>
    /// The same check a rule's <c>context=</c> gets, for the same reason: the widget is
    /// correct as written and will never show anything, and the symptom - an icon that
    /// never appears - looks exactly like a widget that was never written. A warning,
    /// because the bar still builds. Walked over the KDL rather than the built widgets
    /// so it needs nothing the widgets do not already say.
    /// </remarks>
    private static void WarnAboutUndeclaredContextSources(
        KdlNode bar, List<string> declaredContexts, List<Diagnostic> diagnostics)
    {
        foreach (KdlNode profile in bar.ChildrenNamed("profile"))
        {
            CheckTooltip(profile);
            foreach (KdlNode zone in profile.ChildrenNamed("zone"))
            {
                CheckTooltip(zone);
                foreach (KdlNode widget in WidgetNodes(zone))
                {
                    CheckTooltip(widget);
                    if (widget.Name is not ("text" or "group")) continue;
                    if (widget.Name == "text" && (SettingText(widget, "template") ?? widget.Argument(0)?.AsString()) is { } template)
                    {
                        foreach (string source in Template.Dependencies(template))
                            Check(source, Setting(widget, "template")?.Span ?? widget.Span);
                    }

                    foreach (KdlNode condition in widget.ChildrenNamed("when"))
                    {
                        if (Setting(condition, "of") is { } of) Check(of.AsString(), of.Span);
                    }
                }
            }
        }

        void CheckTooltip(KdlNode node)
        {
            if (Setting(node, "tooltip") is not { StringValue: { } text } value) return;
            foreach (string source in Template.Dependencies(text)) Check(source, value.Span);
        }

        void Check(string source, TextSpan span)
        {
            if (!source.StartsWith(ActiveContexts.KeyPrefix, StringComparison.Ordinal)) return;

            string name = source[ActiveContexts.KeyPrefix.Length..];
            if (declaredContexts.Contains(name, StringComparer.OrdinalIgnoreCase)) return;

            diagnostics.Add(Diagnostic.Warning(
                "TAJ0021",
                $"'{source}' reads context '{name}', which the contexts section does not declare; it will always be empty.",
                span,
                declaredContexts.Count == 0
                    ? "No contexts are declared. Add a contexts { } section with a context of that name."
                    : Suggestion.Closest(name, declaredContexts) is { } guess
                        ? $"Did you mean 'context.{guess}'?"
                        : $"Declared: {string.Join(", ", declaredContexts)}."));
        }
    }

    /// <summary>
    /// Gives each sparkline that reads a history, and does not say how many points it
    /// holds, the history's own count - so the graph fills in from the right over its
    /// first minute rather than stretching two readings across the whole width - and
    /// points out a sparkline reading the bare source where the history was meant.
    /// </summary>
    /// <remarks>
    /// After the profiles rather than during, because the sources are a sibling
    /// section and the widget parser does not see them; one pass over the finished
    /// widgets is simpler than threading the list through three methods.
    /// </remarks>
    private static void FitSparklinesToTheirHistories(
        IEnumerable<BarProfile> profiles, List<SourceSpec> sources, KdlNode bar, List<Diagnostic> diagnostics)
    {
        Dictionary<string, int> histories = new(StringComparer.OrdinalIgnoreCase);

        foreach (SourceSpec spec in sources)
            if (spec.History is { } kept) histories[spec.Name] = kept;

        if (histories.Count == 0) return;

        foreach (SparklineWidget sparkline in Flatten(profiles.SelectMany(p => p.Zones).SelectMany(z => z.Widgets)).OfType<SparklineWidget>())
        {
            if (sparkline.Points is not null) continue;

            if (sparkline.Source.EndsWith(HistorySource.Suffix, StringComparison.OrdinalIgnoreCase) &&
                histories.TryGetValue(sparkline.Source[..^HistorySource.Suffix.Length], out int capacity))
            {
                sparkline.Points = capacity;
            }
        }

        // Walked over the KDL for the span, as the context check is. A sparkline on
        // `cpu` where `cpu` keeps a history shows one reading - the latest - for ever,
        // which looks like a graph that never started.
        foreach (KdlNode profile in bar.ChildrenNamed("profile"))
        {
            foreach (KdlNode zone in profile.ChildrenNamed("zone"))
            {
                foreach (KdlNode widget in WidgetNodes(zone))
                {
                    if (widget.Name != "sparkline") continue;
                    KdlValue? written = Setting(widget, "source") ?? widget.Argument(0);
                    if (written is null) continue;

                    string source = written.AsString();
                    if (!histories.ContainsKey(source)) continue;

                    string history = HistorySource.NameFor(source);

                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0039",
                        $"This sparkline reads '{source}', which is one reading at a time; its history is '{history}'.",
                        written.Span,
                        $"Write source=\"{history}\"."));
                }
            }
        }
    }

    /// <summary>
    /// The names the <c>contexts</c> section declares, in order, from the same document
    /// the bar was read from.
    /// </summary>
    /// <remarks>
    /// Names only, and nothing is reported about the section: whether a context is
    /// well-formed is the window manager's loader's business, and it says so with its
    /// own codes. Reporting it here as well would show every mistake twice.
    /// </remarks>
    private static List<string> DeclaredContexts(KdlDocument document)
    {
        if (document.Node("contexts") is not { } section) return [];

        List<string> names = [];

        foreach (KdlNode context in section.ChildrenNamed("context"))
            if (context.Argument(0)?.AsString() is { Length: > 0 } name)
                names.Add(name);

        return names;
    }

    /// <summary>The settings a widget of the given kind accepts, or null if it is not a widget.</summary>
    /// <remarks>
    /// Null for an unrecognised kind, so nothing is said about its properties. The
    /// zone that contains it has already reported the kind itself, and adding a
    /// complaint about every property on a node the user has been told is wrong
    /// buries the one that matters.
    /// </remarks>
    private static string[]? KnownKeysFor(string widget) => widget switch
    {
        "workspaces" => KnownWorkspacesKeys,
        "spacer" => KnownSpacerKeys,
        "text" => KnownTextKeys,
        "icon" => KnownIconKeys,
        "sparkline" => KnownSparklineKeys,
        "meter" => KnownMeterKeys,
        "layout" => KnownLayoutKeys,
        "group" => KnownGroupKeys,
        _ => null,
    };

    /// <summary>
    /// Reports anything the loader does not recognise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Taj used to drop unknown nodes without a word, on the grounds that a config
    /// written for a newer Taj should still produce a working bar. That is a good
    /// reason to keep loading, and no reason at all to keep quiet: the overwhelmingly
    /// more common case is not a config from the future but a typo, and the symptom is
    /// a setting that appears to have no effect.
    /// </para>
    /// <para>
    /// So they stay warnings rather than errors - the bar still builds - and they say
    /// what was probably meant. The same treatment the window manager's own loader
    /// gives its sections and settings, which this file had never had.
    /// </para>
    /// <para>
    /// Both children and properties, because a setting can be written either way.
    /// </para>
    /// </remarks>
    private static void WarnAboutUnknown(
        KdlNode node, string[] known, string what, string code, List<Diagnostic> diagnostics)
    {
        foreach (KdlNode child in node.Children) Warn(child.Name, child.Span);

        foreach ((string name, KdlValue value) in node.Properties) Warn(name, value.Span);

        void Warn(string name, TextSpan span)
        {
            if (known.Contains(name, StringComparer.OrdinalIgnoreCase)) return;

            string? guess = Suggestion.Closest(name, known);

            diagnostics.Add(Diagnostic.Warning(
                code,
                $"Unknown {what} '{name}'; it will be ignored.",
                span,
                guess is null ? null : $"Did you mean '{guess}'?"));
        }
    }

    private static string? SettingText(KdlNode node, string name) =>
        Setting(node, name)?.AsString();

    private static string? ParseTooltip(KdlNode node, List<Diagnostic> diagnostics)
    {
        KdlNode? child = node.Child("tooltip");
        KdlValue? value = child is null ? node.Property("tooltip") : child.Argument(0);
        if (child is null && value is null) return null;
        if (value is { Kind: KdlValueKind.Text }) return value.StringValue;

        diagnostics.Add(Diagnostic.Warning(
            "TAJ0046", "A tooltip needs text or a template.", value?.Span ?? child?.Span ?? node.Span,
            "Write tooltip=\"Click to switch layouts\" or tooltip=\"{{ window.title }}\"."));
        return null;
    }

    private static int? SettingInt(KdlNode node, string name) =>
        Setting(node, name) is { } value && value.TryAsInt(out int result) ? result : null;

    private static double? SettingDouble(KdlNode node, string name) =>
        Setting(node, name) is { } value && value.TryAsDouble(out double result) ? result : null;

    private static bool? SettingBool(KdlNode node, string name) =>
        Setting(node, name) is { } value && value.TryAsBool(out bool result) ? result : null;

    /// <summary>Profile settings that widgets absorb and BarProfile does not keep.</summary>
    private readonly record struct ProfileText(Colour Foreground, FontStyle Font, int Padding);

    private static BarProfile? ParseProfile(
        KdlNode node,
        Dictionary<string, BarProfile> existing,
        Dictionary<string, ProfileText> inheritedText,
        List<Diagnostic> diagnostics)
    {
        string? name = node.Argument(0)?.AsString();

        if (name is null)
        {
            diagnostics.Add(Diagnostic.Error("TAJ0004", "A bar profile must be named.", node.Span));
            return null;
        }

        WarnAboutUnknown(node, KnownProfileKeys, "setting in a profile", "TAJ0014", diagnostics);
        WarnAboutBadColours(node, "the profile", diagnostics);

        // `extends` lets a profile change one thing about another, which is what
        // makes a per-workspace variant a few lines rather than a duplicate.
        BarProfile? parent = SettingText(node, "extends") is { } parentName &&
                             existing.TryGetValue(parentName, out BarProfile? found)
            ? found
            : null;

        // A parent that does not exist - misspelt, or declared later in the file -
        // left the profile on the built-in defaults without a word, which is the
        // class of mistake `extends` exists to make rare.
        if (SettingText(node, "extends") is { } wanted && parent is null)
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0029",
                $"Profile extends \"{wanted}\", which is not a profile declared above it; the built-in defaults are used instead.",
                Setting(node, "extends")?.Span ?? node.Span,
                Suggestion.Closest(wanted, [.. existing.Keys]) is { } guess
                    ? $"Did you mean '{guess}'? A parent has to be declared before the profile that extends it."
                    : "A parent has to be declared before the profile that extends it."));
        }

        string? edgeText = SettingText(node, "edge");

        BarEdge edge = edgeText?.ToLowerInvariant() switch
        {
            "bottom" => BarEdge.Bottom,
            "top" => BarEdge.Top,
            null => parent?.Edge ?? BarEdge.Top,
            _ => Unknown(edgeText, "edge", "top or bottom", parent?.Edge ?? BarEdge.Top),
        };

        BarEdge Unknown(string written, string key, string accepted, BarEdge fallback)
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0030",
                $"'{key}' is \"{written}\", which is not one of {accepted}; the bar sits at the {fallback.ToString().ToLowerInvariant()}.",
                Setting(node, key)?.Span ?? node.Span));

            return fallback;
        }

        int height = SettingInt(node, "height") ?? parent?.Height ?? 26;

        // What is written replaces what is inherited whole: a colour written here also
        // replaces the parent's gradient, and a gradient its colour. Inheriting the half
        // that was not mentioned would draw a gradient nobody wrote for this profile.
        Paint? writtenBackground = ParsePaint(SettingText(node, "background"));
        Paint? writtenBorder = ParsePaint(SettingText(node, "border"));

        Colour background = writtenBackground?.Colour
            ?? parent?.Background
            ?? new Colour(0x1E, 0x1E, 0x2E);

        // Everything below inherits from the profile being extended. Falling back to
        // the built-in defaults instead makes a variant differ from its parent in
        // ways the config never mentions - a slimmer bar that also, inexplicably,
        // used a smaller font and a different text colour.
        ProfileText inherited =
            SettingText(node, "extends") is { } from && inheritedText.TryGetValue(from, out ProfileText inheritedFound)
                ? inheritedFound
                : new ProfileText(
                    new Colour(0xCD, 0xD6, 0xF4),
                    new FontStyle("Segoe UI", 12),
                    6);

        Colour foreground = ParseColour(SettingText(node, "foreground")) ?? inherited.Foreground;

        var font = new FontStyle(
            SettingText(node, "font") ?? inherited.Font.Family,
            SettingInt(node, "font-size") ?? inherited.Font.Size);

        // Zones are merged with the parent's by id, not substituted for them.
        //
        // Replacing wholesale contradicts what `extends` is for. A variant that
        // redefined only "left" and "right" lost the inherited "centre" - and with it
        // the only zone that grows, so the remaining zones packed against the left
        // edge and the clock appeared on the wrong side of the bar. The failure was
        // in the layout rather than the zone that went missing, which made it look
        // like an alignment bug.
        //
        // To empty a zone rather than inherit it, redeclare it with no widgets.
        List<BarZone> zones = parent is not null ? [.. parent.Zones] : [];

        foreach (KdlNode zoneNode in node.ChildrenNamed("zone"))
        {
            BarZone? zone = ParseZone(zoneNode, foreground, font, diagnostics);
            if (zone is null) continue;

            int existingIndex = zones.FindIndex(z =>
                string.Equals(z.Id, zone.Id, StringComparison.OrdinalIgnoreCase));

            // Overridden in place, so the inherited order survives: a redefined
            // "right" stays on the right rather than moving to wherever it was
            // written in the file.
            if (existingIndex >= 0) zones[existingIndex] = zone;
            else zones.Add(zone);
        }

        int padding = SettingInt(node, "padding") ?? inherited.Padding;
        int inset = Inset(node, height, parent, diagnostics);

        // Recorded so a profile extending this one inherits what was resolved here,
        // rather than what was written here - inheritance should chain.
        inheritedText[name] = new ProfileText(foreground, font, padding);

        return new BarProfile(name, edge, height, background, Edges.Symmetric(padding, inset), zones)
        {
            Tooltip = ParseTooltip(node, diagnostics) ?? parent?.Tooltip,
            Backdrop = ParseBackdrop(node, diagnostics) ?? parent?.Backdrop ?? BarBackdrop.None,
            Margin = NonNegative(node, "margin", diagnostics) ?? parent?.Margin ?? 0,
            Radius = NonNegative(node, "radius", diagnostics) ?? parent?.Radius ?? 0,
            Border = writtenBorder?.Colour ?? parent?.Border ?? Colour.Transparent,
            BackgroundGradient = writtenBackground is { } ownBackground ? ownBackground.Gradient : parent?.BackgroundGradient,
            BorderGradient = writtenBorder is { } ownBorder ? ownBorder.Gradient : parent?.BorderGradient,
        };
    }

    /// <summary>Reads <c>backdrop</c>, or null when the profile does not say.</summary>
    /// <remarks>
    /// A name the compositor does not know is reported and ignored rather than
    /// guessed at: the difference between mica and acrylic is the whole reason to
    /// write the setting, and silently substituting one for a typo of the other would
    /// look like the setting having no effect.
    /// </remarks>
    private static BarBackdrop? ParseBackdrop(KdlNode node, List<Diagnostic> diagnostics)
    {
        if (Setting(node, "backdrop") is not { } value) return null;

        string? text = value.AsString();

        switch (text?.ToLowerInvariant())
        {
            case "none": return BarBackdrop.None;
            case "mica": return BarBackdrop.Mica;
            case "acrylic": return BarBackdrop.Acrylic;
            case "tabbed" or "mica-alt": return BarBackdrop.Tabbed;

            default:
                diagnostics.Add(Diagnostic.Warning(
                    "TAJ0024",
                    $"Unknown backdrop '{text}'; the bar will have none.",
                    value.Span,
                    "Write backdrop \"acrylic\", \"mica\", \"tabbed\" or \"none\"."));

                return null;
        }
    }

    /// <summary>
    /// Reads <c>inset</c>: the room above and below the widgets, inherited when not written.
    /// </summary>
    /// <remarks>
    /// An inset that leaves no band between its two halves is reported and dropped
    /// rather than honoured. Every widget would be laid out in no height at all, and the
    /// bar would draw its text with no pill behind anything - which reads as the setting
    /// doing something strange, not as a number that was too big.
    /// </remarks>
    private static int Inset(KdlNode node, int height, BarProfile? parent, List<Diagnostic> diagnostics)
    {
        int inset = NonNegative(node, "inset", diagnostics) ?? parent?.Padding.Top ?? 0;

        if (inset > 0 && inset * 2 >= height)
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0043",
                $"'inset' is {inset}, which leaves no room for the widgets in a bar {height} high; they are not inset.",
                Setting(node, "inset")?.Span ?? node.Span,
                $"Write an inset under half the height, such as inset {Math.Max(1, height / 6)}."));

            return 0;
        }

        return inset;
    }

    /// <summary>Reads a pixel measure that cannot sensibly be negative.</summary>
    private static int? NonNegative(KdlNode node, string name, List<Diagnostic> diagnostics)
    {
        if (Setting(node, name) is not { } value) return null;

        if (!value.TryAsInt(out int amount))
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0025", $"'{name}' must be a whole number of pixels.", value.Span, $"Write {name} 8."));

            return null;
        }

        if (amount < 0)
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0025", $"'{name}' cannot be negative ({amount}).", value.Span, $"Write {name} 0 for none."));

            return null;
        }

        return amount;
    }

    private static BarZone? ParseZone(
        KdlNode node, Colour foreground, FontStyle font, List<Diagnostic> diagnostics)
    {
        string id = node.Argument(0)?.AsString() ?? "zone";

        WarnAboutUnknown(node, KnownZoneKeys, "widget or setting in a zone", "TAJ0015", diagnostics);

        string justifyText = SettingText(node, "justify") ?? "start";

        JustifyContent justify = justifyText.ToLowerInvariant() switch
        {
            "start" => JustifyContent.Start,
            "center" or "centre" => JustifyContent.Center,
            "end" => JustifyContent.End,
            "space-between" => JustifyContent.SpaceBetween,
            "space-around" => JustifyContent.SpaceAround,
            _ => UnknownJustify(),
        };

        JustifyContent UnknownJustify()
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0030",
                $"'justify' is \"{justifyText}\", which is not one of start, center, end, space-between or space-around; the widgets start at the left.",
                Setting(node, "justify")?.Span ?? node.Span));

            return JustifyContent.Start;
        }

        double grow = SettingDouble(node, "grow") ?? 0;
        int gap = SettingInt(node, "gap") ?? 6;

        // An island: one pill behind the whole zone, so a group of readouts can read as
        // a group without a background on each. Nothing by default.
        WarnAboutBadColours(node, $"zone '{id}'", diagnostics);

        Paint? islandBorder = ParsePaint(SettingText(node, "border"));
        Paint? islandBackground = ParsePaint(SettingText(node, "background"));

        VisualStyle island = VisualStyle.Default with
        {
            Background = islandBackground?.Colour ?? Colour.Transparent,
            Gradient = islandBackground?.Gradient,
            CornerRadius = NonNegative(node, "radius", diagnostics) ?? 0,
            BorderColour = islandBorder?.Colour ?? Colour.Transparent,
            BorderGradient = islandBorder?.Gradient,
            BorderWidth = islandBorder is null ? 0 : 1,
        };

        int islandPadding = NonNegative(node, "padding", diagnostics) ?? 0;

        List<IWidget> widgets = [];

        foreach (KdlNode widgetNode in node.Children)
        {
            IWidget? widget = ParseWidget(widgetNode, foreground, font, diagnostics);
            if (widget is not null) widgets.Add(widget);
        }

        return new BarZone(id, justify, grow, gap, widgets)
        {
            Style = island,
            Padding = islandPadding,
            Tooltip = ParseTooltip(node, diagnostics),
        };
    }

    /// <summary>
    /// Reads the <c>when value="…"</c> children of a text widget.
    /// </summary>
    /// <remarks>
    /// Each one restates only what differs, inheriting everything else from the
    /// widget, so marking a value usually costs a colour and nothing more.
    /// </remarks>
    /// <summary>
    /// Reads what the pointer does to a widget: <c>on-click</c>, <c>on-right-click</c>,
    /// <c>on-middle-click</c>, <c>on-scroll-up</c> and <c>on-scroll-down</c>.
    /// </summary>
    /// <remarks>
    /// The one verb the bar answers itself is checked here, because it is the one verb
    /// the window manager will never get the chance to refuse. Everything else is the
    /// window manager's to judge, when the gesture happens.
    /// </remarks>
    private static PointerActions ParsePointerActions(KdlNode node, string id, List<Diagnostic> diagnostics)
    {
        var actions = new PointerActions(
            Click: SettingText(node, "on-click"),
            RightClick: SettingText(node, "on-right-click"),
            MiddleClick: SettingText(node, "on-middle-click"),
            ScrollUp: SettingText(node, "on-scroll-up"),
            ScrollDown: SettingText(node, "on-scroll-down"),
            DoubleClick: SettingText(node, "on-double-click"));

        foreach ((string key, string command) in actions.Commands())
        {
            if (KeyboardCommand.Recognises(command) &&
                !KeyboardCommand.TryParse(command, out _, out string? problem))
            {
                diagnostics.Add(Diagnostic.Warning(
                    "TAJ0023",
                    $"'{id}' has {key}=\"{command}\", which the bar cannot perform: {problem}",
                    Setting(node, key)?.Span ?? node.Span,
                    $"The gesture will be refused. Write {key}=\"keyboard next\" to cycle the input language."));
            }

            // The same judgement for the other verb the bar answers itself.
            if (MediaCommand.Recognises(command) &&
                !MediaCommand.TryParse(command, out _, out string? mediaProblem))
            {
                diagnostics.Add(Diagnostic.Warning(
                    "TAJ0023",
                    $"'{id}' has {key}=\"{command}\", which the bar cannot perform: {mediaProblem}",
                    Setting(node, key)?.Span ?? node.Span,
                    $"The gesture will be refused. Write {key}=\"media play-pause\" to press the play/pause key."));
            }
        }

        return actions;
    }

    private static List<WidgetCondition> ParseConditions(
        KdlNode node, VisualStyle baseStyle, FontStyle baseFont, List<Diagnostic> diagnostics)
    {
        List<WidgetCondition> conditions = [];

        foreach (KdlNode child in node.ChildrenNamed("when"))
        {
            WarnAboutUnknown(child, KnownConditionKeys, "setting in a 'when' block", "TAJ0017", diagnostics);
            WarnAboutBadColours(child, "a 'when' block", diagnostics);

            // `value` matches, `not` matches everything else. One or the other, and
            // the bare argument form spells `value`.
            string? negated = SettingText(child, "not");
            string? value = negated ?? SettingText(child, "value") ?? child.Argument(0)?.AsString();

            // Or a number: `above`, `below`, or both for a band. A number is compared
            // as one, so `above=9` is true of `10%` and `100`, where a text match on
            // either would have to spell every value out.
            double? above = Threshold(child, "above", diagnostics);
            double? below = Threshold(child, "below", diagnostics);

            if (value is null && above is null && below is null)
            {
                // A `when` with nothing to match held a style that could never apply,
                // and looked exactly like a widget whose colour was wrong.
                if (Setting(child, "above") is null && Setting(child, "below") is null)
                {
                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0033",
                        "A 'when' block names nothing to match; it will never apply.",
                        child.Span,
                        "Write when value=\"HE\", when not=\"splith\", or when above=80 / when below=20."));
                }

                continue;
            }

            if (value is not null && (above is not null || below is not null))
            {
                diagnostics.Add(Diagnostic.Warning(
                    "TAJ0034",
                    "A 'when' block matches either a value or a number, not both; the number is used.",
                    child.Span,
                    "Split it into two when blocks, one with value= and one with above= or below=."));
            }

            var font = baseFont with
            {
                Family = SettingText(child, "font") ?? baseFont.Family,
                Size = SettingInt(child, "font-size") ?? baseFont.Size,
                Bold = SettingBool(child, "bold") ?? baseFont.Bold,
                Italic = SettingBool(child, "italic") ?? baseFont.Italic,
            };

            var style = baseStyle with
            {
                Foreground =
                    ParseColour(SettingText(child, "colour") ?? SettingText(child, "color"))
                    ?? baseStyle.Foreground,
                Font = font,
            };

            // A background restated here replaces the widget's whole, gradient and all.
            if (ParsePaint(SettingText(child, "background")) is { } background) style = Painted(style, background);

            conditions.Add(new WidgetCondition(
                value ?? string.Empty,
                style,
                Negate: negated is not null,
                Source: SettingText(child, "of"))
            {
                Above = above,
                Below = below,
            });
        }

        return conditions;
    }

    /// <summary>Reads <c>above</c> or <c>below</c> on a <c>when</c> block, saying so when it is not a number.</summary>
    private static double? Threshold(KdlNode condition, string key, List<Diagnostic> diagnostics)
    {
        if (Setting(condition, key) is not { } written) return null;

        string text = written.AsString();

        // A quoted number is still a number: "80" and 80 mean the same thing to the
        // person who wrote them.
        if (written.TryAsDouble(out double number) ||
            double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        diagnostics.Add(Diagnostic.Warning(
            "TAJ0035",
            $"'{key}' is \"{text}\", which is not a number; the condition is ignored.",
            written.Span,
            $"Write {key}=80."));

        return null;
    }

    private static IWidget? ParseWidget(
        KdlNode node, Colour foreground, FontStyle font, List<Diagnostic> diagnostics)
    {
        string id = SettingText(node, "id") ?? node.Name;
        string? tooltip = ParseTooltip(node, diagnostics);

        // Typography per widget, not only per profile. The model and the renderer
        // have always supported size, weight and slant - the built-in default profile
        // bolds its own clock - but no config key reached them, so a user's config
        // could not reproduce what Taj shipped with.
        // The family too, per widget: an icon font on one widget - Segoe Fluent
        // Icons for a camera glyph - beside text in the profile's face on the rest.
        var widgetFont = font with
        {
            Family = SettingText(node, "font") ?? font.Family,
            Size = SettingInt(node, "font-size") ?? font.Size,
            Bold = SettingBool(node, "bold") ?? font.Bold,
            Italic = SettingBool(node, "italic") ?? font.Italic,
        };

        Paint? background = ParsePaint(SettingText(node, "background"));

        var style = VisualStyle.Default with
        {
            Foreground = ParseColour(SettingText(node, "colour") ?? SettingText(node, "color")) ?? foreground,
            Background = background?.Colour ?? Colour.Transparent,
            Gradient = background?.Gradient,
            Font = widgetFont,
            CornerRadius = SettingInt(node, "radius") ?? 0,
        };

        // A minimum width stops a readout jittering as its text changes - a clock
        // whose digits are not all the same width, a title that comes and goes - and a
        // maximum caps one that would otherwise take the whole zone.
        var box = new BoxStyle(
            Padding: Edges.Symmetric(6, 0),
            MinWidth: Math.Max(0, SettingInt(node, "min-width") ?? 0),
            MaxWidth: SettingInt(node, "max-width") is { } max && max > 0 ? max : null);

        if (KnownKeysFor(node.Name) is { } widgetKeys)
            WarnAboutUnknown(node, widgetKeys, $"setting on a '{node.Name}' widget", "TAJ0016", diagnostics);

        WarnAboutBadColours(node, $"'{id}'", diagnostics);

        switch (node.Name)
        {
            case "workspaces":
            {
                VisualStyle activeStyle = Painted(
                    style,
                    ParsePaint(SettingText(node, "active-background")) ?? new Paint(new Colour(0x8D, 0xBC, 0xFF), null)) with
                {
                    Foreground = ParseColour(SettingText(node, "active-colour")
                        ?? SettingText(node, "active-color"))
                        ?? new Colour(0x1E, 0x1E, 0x2E),
                    CornerRadius = SettingInt(node, "radius") ?? 4,
                };

                // Only built when asked for. Falling back to the active style is
                // right on a single monitor, where the focused workspace and the
                // displayed one are never different.
                Colour? focusedColour = ParseColour(
                    SettingText(node, "focused-colour") ?? SettingText(node, "focused-color"));

                Paint? focusedBackground = ParsePaint(SettingText(node, "focused-background"));

                VisualStyle? focusedStyle = focusedColour is null && focusedBackground is null
                    ? null
                    : (focusedBackground is { } focusedPaint ? Painted(activeStyle, focusedPaint) : activeStyle) with
                    {
                        Foreground = focusedColour ?? activeStyle.Foreground,
                    };

                return new WorkspacesWidget(id)
                {
                    Tooltip = tooltip,
                    ActiveStyle = activeStyle,
                    FocusedStyle = focusedStyle,
                    OccupiedStyle = style,
                    EmptyStyle = style with
                    {
                        Foreground = ParseColour(SettingText(node, "empty-colour")
                            ?? SettingText(node, "empty-color"))
                            ?? style.Foreground.WithAlpha(110),
                    },
                    HoverStyle = Painted(
                        style,
                        ParsePaint(SettingText(node, "hover-background")) ?? new Paint(Hover.Faint, null)) with
                    {
                        Foreground = ParseColour(SettingText(node, "hover-colour")
                            ?? SettingText(node, "hover-color"))
                            ?? style.Foreground,
                        CornerRadius = SettingInt(node, "radius") ?? 4,
                    },
                    HideEmpty = SettingBool(node, "hide-empty") ?? false,
                    Scrolls = SettingBool(node, "scroll") ?? true,
                };
            }

            case "spacer":
                return new SpacerWidget(
                    id,
                    SettingInt(node, "width"),
                    SettingDouble(node, "grow") ?? 1) { Tooltip = tooltip };

            case "text":
            {
                string? template = SettingText(node, "template") ?? node.Argument(0)?.AsString();

                if (template is null)
                {
                    diagnostics.Add(Diagnostic.Error(
                        "TAJ0005", "A text widget needs a template.", node.Span,
                        "Write text template=\"{{ clock }}\"."));
                    return null;
                }

                PointerActions actions = ParsePointerActions(node, id, diagnostics);
                Paint? hoverBackground = ParsePaint(SettingText(node, "hover-background"));
                Colour? hoverForeground = ParseColour(SettingText(node, "hover-colour") ?? SettingText(node, "hover-color"));

                // A hover on something that cannot be clicked would claim it can be.
                if (!actions.Any && (hoverBackground is not null || hoverForeground is not null))
                {
                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0022",
                        $"'{id}' has a hover colour but no on-click; only a control changes colour on hover.",
                        node.Span,
                        "Add on-click=\"...\" to make it a control, or drop the hover settings."));
                }

                // The room either side of the text, which is also the pill's: six unless
                // said. Less inside a group, where the picture beside it already has room
                // of its own and the gap between a logo and its name was twice the edge.
                Edges padding = Edges.Symmetric(NonNegative(node, "padding", diagnostics) ?? 6, 0);

                return new TemplateWidget(id, template, style, box with { Padding = padding })
                {
                    Tooltip = tooltip,
                    Actions = actions,
                    Conditions = ParseConditions(node, style, widgetFont, diagnostics),
                    HoverStyle = hoverBackground is null && hoverForeground is null
                        ? null
                        : VisualStyle.Default with
                        {
                            Background = hoverBackground?.Colour ?? Colour.Transparent,
                            Gradient = hoverBackground?.Gradient,
                            Foreground = hoverForeground ?? Colour.Transparent,
                        },
                };
            }

            case "icon":
            {
                // The focused window's icon unless told otherwise; any source that
                // publishes the same shape would do. Sized for the bar it usually sits
                // in: 20 pixels is a 34-pixel bar's text height, near enough.
                string source = SettingText(node, "source") ?? FocusedWindow.IconKey;
                int size = SettingInt(node, "size") ?? 20;

                if (size <= 0)
                {
                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0025", $"'size' must be a positive number of pixels ({size}).",
                        Setting(node, "size")?.Span ?? node.Span, "Write size=20."));

                    size = 20;
                }

                PointerActions actions = ParsePointerActions(node, id, diagnostics);

                // A picture has no text colour; a colour written on it is the one
                // thing here that would silently do nothing.
                if ((SettingText(node, "colour") ?? SettingText(node, "color")) is not null)
                {
                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0016",
                        $"'{id}' is an icon, and an icon has no text to colour; 'colour' will be ignored.",
                        node.Span,
                        "Use background= for a pill behind it."));
                }

                // Padded evenly rather than the text widgets' sideways-only padding, so
                // the pill a clickable icon gains on hover is a square around it.
                return new IconWidget(id, source, size, style, box with { Padding = Edges.All(4) })
                {
                    Tooltip = tooltip,
                    Actions = actions,
                    HoverStyle = WrittenHover(node),
                };
            }

            case "sparkline":
            {
                if (RequiredSource(node, id, diagnostics) is not { } source) return null;

                // Sized for a bar: a minute of readings in the room a clock takes, and
                // as tall as the text beside it, less a little.
                int width = Positive(node, "width", diagnostics) ?? 60;
                int height = Positive(node, "height", diagnostics) ?? 14;

                (double? floor, double? ceiling) = Range(node, diagnostics);

                PointerActions actions = ParsePointerActions(node, id, diagnostics);

                // The line is drawn in `colour` and the wash under it in `fill`, both
                // transparent-aware, so a graph may be a line, a mass, or both.
                return new SparklineWidget(id, source, width, height, style, box with { Padding = Edges.All(2) })
                {
                    Tooltip = tooltip,
                    Thickness = Positive(node, "thickness", diagnostics) ?? 1,
                    Fill = ParseColour(SettingText(node, "fill")) ?? Colour.Transparent,
                    Min = floor,
                    Max = ceiling,
                    Points = Positive(node, "points", diagnostics),
                    Actions = actions,
                    Conditions = ParseConditions(node, style, widgetFont, diagnostics),
                    HoverStyle = WrittenHover(node),
                };
            }

            case "meter":
            {
                if (RequiredSource(node, id, diagnostics) is not { } source) return null;

                string? shapeText = SettingText(node, "shape");

                MeterShape shape = shapeText?.ToLowerInvariant() switch
                {
                    null or "bar" => MeterShape.Bar,
                    "ring" or "circle" => MeterShape.Ring,
                    _ => UnknownShape(shapeText),
                };

                MeterShape UnknownShape(string written)
                {
                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0030",
                        $"'shape' is \"{written}\", which is not one of bar or ring; the meter is a bar.",
                        Setting(node, "shape")?.Span ?? node.Span));

                    return MeterShape.Bar;
                }

                (double? floor, double? ceiling) = Range(node, diagnostics);

                PointerActions actions = ParsePointerActions(node, id, diagnostics);

                // The fill is `colour` and the track `background`, with a faint track
                // when none is written so the level has something to be a level of.
                var meterStyle = (style.HasBackground ? style : style with { Background = new Colour(0xFF, 0xFF, 0xFF, 0x1A) }) with
                {
                    CornerRadius = SettingInt(node, "radius") ?? 3,
                };

                return new MeterWidget(id, source, meterStyle)
                {
                    Tooltip = tooltip,
                    Shape = shape,
                    Width = Positive(node, "width", diagnostics) ?? 60,
                    Height = Positive(node, "height", diagnostics) ?? 6,
                    Vertical = string.Equals(SettingText(node, "direction"), "vertical", StringComparison.OrdinalIgnoreCase),
                    Size = Positive(node, "size", diagnostics) ?? 16,
                    Thickness = Positive(node, "thickness", diagnostics) ?? 3,
                    Start = SettingDouble(node, "start") ?? 0,
                    Sweep = SettingDouble(node, "sweep") ?? 360,
                    Min = floor ?? 0,
                    Max = ceiling ?? 100,
                    Box = box with { Padding = default },
                    Actions = actions,
                    Conditions = ParseConditions(node, style, widgetFont, diagnostics),
                    HoverStyle = WrittenHover(node),
                };
            }

            case "layout":
            {
                // Square unless told otherwise, and the size of the text beside it: a
                // workspace drawn sixteen pixels across is the smallest at which four
                // panes with a pixel between them are still four panes.
                int size = Positive(node, "size", diagnostics) ?? 16;
                int width = Positive(node, "width", diagnostics) ?? size;
                int height = Positive(node, "height", diagnostics) ?? size;

                PointerActions actions = ParsePointerActions(node, id, diagnostics);
                int? panes = ParsePanes(node, diagnostics);

                // Padded evenly, as an icon is, so the pill a clickable one gains on
                // hover is a square around it.
                var widget = new LayoutWidget(id, width, height, style, box with { Padding = Edges.All(4) })
                {
                    Tooltip = tooltip,
                    Source = SettingText(node, "source") ?? LayoutWidget.DefaultSource,
                    Gap = NonNegative(node, "gap", diagnostics) ?? 1,
                    Panes = panes,
                    MainColour = ParseColour(SettingText(node, "main-colour") ?? SettingText(node, "main-color")),
                    Actions = actions,
                    Conditions = ParseConditions(node, style, widgetFont, diagnostics),
                    HoverStyle = WrittenHover(node),
                };

                // Only when written and usable, so the widget's own default stands otherwise.
                if (ParseMinPanes(node, panes, diagnostics) is { } minPanes) widget.MinPanes = minPanes;

                return widget;
            }

            case "group":
            {
                // The widgets inside take the group's colour and font as theirs, as a
                // profile's are taken by its widgets, unless they write their own.
                List<IWidget> children = [];

                foreach (KdlNode child in node.Children)
                {
                    if (child.Name == "when") continue;
                    if (ParseWidget(child, style.Foreground, widgetFont, diagnostics) is { } widget) children.Add(widget);
                }

                if (children.Count == 0)
                {
                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0044",
                        $"Group '{id}' holds no widgets; it will never show.",
                        node.Span,
                        "Put the widgets it groups inside it: group { icon ...; text ... }."));
                }

                // A group shows no text of its own, so a condition that names no source
                // would compare against nothing at all - and `when not=` would then hold
                // for ever, which is worse than never.
                foreach (KdlNode condition in node.ChildrenNamed("when"))
                {
                    if (Setting(condition, "of") is not null) continue;

                    diagnostics.Add(Diagnostic.Warning(
                        "TAJ0045",
                        $"A 'when' block on group '{id}' names no source; a group has no text of its own to match.",
                        condition.Span,
                        "Name what it tests: when of=\"agent.state\" value=\"blocked\" background=\"#f9e2af33\"."));
                }

                return new GroupWidget(
                    id,
                    children,
                    style,
                    box with { Padding = Edges.Symmetric(NonNegative(node, "padding", diagnostics) ?? 0, 0) })
                {
                    Tooltip = tooltip,
                    Gap = NonNegative(node, "gap", diagnostics) ?? 0,
                    Actions = ParsePointerActions(node, id, diagnostics),
                    Conditions = [.. ParseConditions(node, style, widgetFont, diagnostics).Where(c => c.Source is not null)],
                    HoverStyle = WrittenHover(node),
                };
            }

            default:
                // Unknown nodes are ignored rather than fatal, so a config written
                // for a newer Taj still produces a working bar.
                return null;
        }
    }

    /// <summary>
    /// Reads a layout widget's <c>min-panes</c>: the fewest panes drawn while the count
    /// follows the workspace. Null when it was not written, or could not be used.
    /// </summary>
    /// <param name="node">The widget's node.</param>
    /// <param name="panes">What <c>panes</c> resolved to: a fixed count, or null for <c>windows</c>.</param>
    /// <param name="diagnostics">Where a setting that cannot be used is said.</param>
    private static int? ParseMinPanes(KdlNode node, int? panes, List<Diagnostic> diagnostics)
    {
        if (Setting(node, "min-panes") is not { } value) return null;

        // A floor under a fixed count holds nothing up. Said, because a setting that
        // parses and does nothing is the failure this loader exists to prevent.
        if (panes is not null)
        {
            diagnostics.Add(Diagnostic.Warning(
                "TAJ0042",
                "'min-panes' only applies when panes=\"windows\"; with a fixed count it does nothing.",
                value.Span,
                "Write panes=\"windows\" min-panes=4 to follow the workspace with a floor, or drop min-panes."));

            return null;
        }

        if (value.TryAsInt(out int count) && count >= 1 && count <= LayoutThumbnail.MaxPanes) return count;

        string written = value.AsString();
        int most = LayoutThumbnail.MaxPanes;

        diagnostics.Add(Diagnostic.Warning(
            "TAJ0041",
            $"'min-panes' is \"{written}\", which is not a count from 1 to {most}; four is used.",
            value.Span,
            "Write min-panes=4, the fewest that tell every layout apart, or min-panes=1 for the workspace's own count."));

        return null;
    }

    /// <summary>
    /// Reads a layout widget's <c>panes</c>: a count from 1 to 9, the word
    /// <c>windows</c> to follow the workspace, or four when nothing is written.
    /// </summary>
    private static int? ParsePanes(KdlNode node, List<Diagnostic> diagnostics)
    {
        if (Setting(node, "panes") is not { } value) return 4;

        if (value.TryAsInt(out int count) && count >= 1 && count <= LayoutThumbnail.MaxPanes) return count;

        string written = value.AsString();

        if (string.Equals(written, LayoutWidget.WindowsKey, StringComparison.OrdinalIgnoreCase)) return null;

        int most = LayoutThumbnail.MaxPanes;

        diagnostics.Add(Diagnostic.Warning(
            "TAJ0040",
            $"'panes' is \"{written}\", which is not a count from 1 to {most} or the word windows; four are drawn.",
            value.Span,
            "Write panes=4 for the same picture whatever the workspace holds, or panes=\"windows\" to follow it."));

        return 4;
    }

    /// <summary>
    /// The <c>source=</c> a graph or a meter reads, which it cannot do without: a text
    /// widget has a template to say what it shows, and these have only this.
    /// </summary>
    private static string? RequiredSource(KdlNode node, string id, List<Diagnostic> diagnostics)
    {
        string? source = SettingText(node, "source") ?? node.Argument(0)?.AsString();

        if (source is { Length: > 0 }) return source;

        string kind = node.Name;

        diagnostics.Add(Diagnostic.Error(
            "TAJ0037",
            $"'{id}' is a {kind} with no source= to read.",
            node.Span,
            kind == "sparkline"
                ? "Write source=\"cpu.history\", with history=60 on the cpu source."
                : "Write source=\"battery\"."));

        return null;
    }

    /// <summary>A size that has to be a positive whole number of pixels, or null when it was not written or not one.</summary>
    private static int? Positive(KdlNode node, string name, List<Diagnostic> diagnostics)
    {
        if (Setting(node, name) is not { } value) return null;

        if (value.TryAsInt(out int amount) && amount > 0) return amount;

        string written = value.AsString();

        diagnostics.Add(Diagnostic.Warning(
            "TAJ0025",
            $"'{name}' must be a positive whole number ({written}); the default is used.",
            value.Span,
            $"Write {name}=60."));

        return null;
    }

    /// <summary>
    /// The <c>min</c> and <c>max</c> of a scale, either or both, with a word when they
    /// are the wrong way round - which would otherwise fill a meter at nought.
    /// </summary>
    private static (double? Min, double? Max) Range(KdlNode node, List<Diagnostic> diagnostics)
    {
        double? min = SettingDouble(node, "min");
        double? max = SettingDouble(node, "max");

        if (min is { } low && max is { } high && high <= low)
        {
            string written = $"max={Numbers.Format(high)} min={Numbers.Format(low)}";

            diagnostics.Add(Diagnostic.Warning(
                "TAJ0038",
                $"'max' is not above 'min' ({written}); the defaults are used.",
                Setting(node, "max")?.Span ?? node.Span,
                "Write min=0 max=100."));

            return (null, null);
        }

        return (min, max);
    }

    private static Colour? ParseColour(string? text) =>
        Colour.TryParse(text, out Colour colour) ? colour : null;

    /// <summary>A background or a border as written: one colour, or a gradient.</summary>
    /// <param name="Colour">The colour, or the gradient's average standing in for it.</param>
    /// <param name="Gradient">The gradient, or null for one colour.</param>
    private readonly record struct Paint(Colour Colour, Gradient? Gradient);

    /// <summary>Reads a background or a border: a colour first, then two or more of them as a gradient.</summary>
    private static Paint? ParsePaint(string? text) =>
        Colour.TryParse(text, out Colour colour) ? new Paint(colour, null)
        : Gradient.TryParse(text, out Gradient? gradient) ? new Paint(gradient!.Average, gradient)
        : null;

    /// <summary>A style with its background replaced by what was written, gradient and all.</summary>
    private static VisualStyle Painted(VisualStyle style, Paint paint) =>
        style with { Background = paint.Colour, Gradient = paint.Gradient };

    /// <summary>The <c>hover-background</c> written on a widget, as the style its hover is drawn from; null when none is.</summary>
    private static VisualStyle? WrittenHover(KdlNode node) =>
        ParsePaint(SettingText(node, "hover-background")) is { } paint ? Painted(VisualStyle.Default, paint) : null;

    /// <summary>Every setting on a node that is a colour, wherever it appears.</summary>
    private static readonly string[] ColourKeys =
    [
        "background", "foreground", "colour", "color", "border", "fill",
        "main-colour", "main-color",
        "active-background", "active-colour", "active-color",
        "focused-background", "focused-colour", "focused-color",
        "empty-colour", "empty-color",
        "hover-background", "hover-colour", "hover-color",
    ];

    /// <summary>The colour settings that may be a gradient instead: every background, and a bar's or a zone's border.</summary>
    private static readonly string[] PaintKeys =
        ["background", "border", "active-background", "focused-background", "hover-background"];

    /// <summary>
    /// Says so for a colour that was written and could not be read.
    /// </summary>
    /// <remarks>
    /// Every colour falls back to something - inherited, or the default - when it does
    /// not parse, which is the right behaviour and the wrong silence: `#12345`,
    /// `red`, `accent 400%` all produced a bar in the default colours and a clean
    /// `check-config`, and a mistyped colour is the commonest slip a bar config has.
    /// A gradient is read wherever one may be drawn, and is still a mistake on a text
    /// colour, where nothing would draw it.
    /// </remarks>
    private static void WarnAboutBadColours(KdlNode node, string where, List<Diagnostic> diagnostics)
    {
        foreach (string key in ColourKeys)
        {
            if (Setting(node, key) is not { } value) continue;

            string text = value.AsString();
            bool paint = PaintKeys.Contains(key);

            if (text.Length == 0 || Colour.TryParse(text, out _) || (paint && Gradient.TryParse(text, out _))) continue;

            diagnostics.Add(Diagnostic.Warning(
                "TAJ0031",
                $"'{key}' on {where} is \"{text}\", which is not a colour; the default is used.",
                value.Span,
                paint
                    ? "Colours are #rgb, #rrggbb, #rrggbbaa, or accent, each optionally followed by an opacity such as 40%. Two or more, optionally after horizontal or vertical, are a gradient."
                    : "Colours are #rgb, #rrggbb, #rrggbbaa, or accent, each optionally followed by an opacity such as 40%."));
        }
    }

    /// <summary>Sources always available, without being declared.</summary>
    private static IEnumerable<SourceSpec> DefaultSources() =>
    [
        // Polled faster than it displays: Publish suppresses unchanged values, so a
        // clock showing minutes still only redraws once a minute.
        new SourceSpec("clock", "time", "HH:mm", TimeSpan.FromMilliseconds(500)),
        new SourceSpec("date", "time", "ddd d MMM", TimeSpan.FromSeconds(30)),
    ];

    /// <summary>
    /// A usable bar for someone who has configured nothing.
    /// </summary>
    /// <remarks>
    /// Workspaces on the left, window title in the middle, clock on the right - the
    /// arrangement nearly everyone builds anyway.
    /// </remarks>
    public static TajConfig CreateDefault()
    {
        var background = new Colour(0x1E, 0x1E, 0x2E);
        var foreground = new Colour(0xCD, 0xD6, 0xF4);
        var accent = new Colour(0x8D, 0xBC, 0xFF);

        var font = new FontStyle("Segoe UI", 12);
        var style = VisualStyle.Default with { Foreground = foreground, Font = font };
        var padded = new BoxStyle(Padding: Edges.Symmetric(6, 0));

        var profile = new BarProfile(
            "default",
            BarEdge.Top,
            26,
            background,
            Edges.Symmetric(6, 0),
            [
                new BarZone("left", JustifyContent.Start, 0, 4,
                [
                    new WorkspacesWidget("workspaces")
                    {
                        ActiveStyle = style with
                        {
                            Background = accent,
                            Foreground = background,
                            CornerRadius = 4,
                        },
                        OccupiedStyle = style,
                        EmptyStyle = style with { Foreground = foreground.WithAlpha(110) },
                    },
                ]),

                new BarZone("centre", JustifyContent.Center, 1, 6,
                [
                    new TemplateWidget(
                        "title", "{{ window.title | truncate:80 }}", style, padded),
                ]),

                new BarZone("right", JustifyContent.End, 0, 10,
                [
                    // Says "suspended" or "paused" and is otherwise absent, because an
                    // empty template hides its widget. Both states change what Shubbak
                    // does without changing anything on screen - a suspended window
                    // manager looks exactly like a crashed one until you press a key -
                    // so this is the only warning the user gets.
                    //
                    // First in the zone and in red, deliberately. It is the one thing
                    // here that means something is not working.
                    new TemplateWidget("status", "{{ status }}",
                        style with { Foreground = new Colour(0xF3, 0x8B, 0xA8) }, padded),
                    new TemplateWidget("mode", "{{ binding_mode }}",
                        style with { Foreground = new Colour(0xF9, 0xE2, 0xAF) }, padded),
                    new TemplateWidget("layout", "{{ layout }}",
                        style with { Foreground = foreground.WithAlpha(160) }, padded),
                    new TemplateWidget("date", "{{ date }}", style, padded),
                    new TemplateWidget("clock", "{{ clock }}",
                        style with { Font = font with { Bold = true } }, padded),
                ]),
            ]);

        return new TajConfig(
            new Dictionary<string, BarProfile>(StringComparer.OrdinalIgnoreCase) { ["default"] = profile },
            [],
            profile,
            [.. DefaultSources()]);
    }

    /// <summary>Creates the sources described by config.</summary>
    /// <param name="specs">The declared sources.</param>
    /// <param name="keyboardLanguage">
    /// Reads the current input language, supplied by the host.
    /// </param>
    /// <param name="startProcess">The host's script worker ownership policy.</param>
    /// <remarks>
    /// The keyboard language cannot be read without Win32, and this assembly is
    /// deliberately free of it - it is the part that can be tested without a desktop.
    /// The host passes the reader in, so this stays the single place that knows what
    /// kinds of source exist.
    /// </remarks>
    public static IEnumerable<ISource> CreateSources(
        IReadOnlyList<SourceSpec> specs, Func<string>? keyboardLanguage = null,
        Func<System.Diagnostics.ProcessStartInfo, Shubbak.Core.Processes.WorkerProcess>? startProcess = null)
    {
        ArgumentNullException.ThrowIfNull(specs);

        foreach (SourceSpec spec in specs)
        {
            SourceBase? source = null;

            switch (spec.Kind.ToLowerInvariant())
            {
                case "time":
                    source = new ClockSource(
                        spec.Name, spec.Argument, spec.Interval, spec.TimeZone, spec.Culture);
                    break;

                case "command":
                    // With an interval written, the program is run on that schedule and
                    // its last line is the value; without one it is kept running and
                    // every line it prints is.
                    if (spec.Argument.Length > 0)
                        source = new ProcessSource(spec.Name, spec.Argument, interval: spec.IntervalWasWritten ? spec.Interval : null, startProcess: startProcess);
                    break;

                case "keyboard":
                    if (keyboardLanguage is null)
                    {
                        Log.Warn(LogCategory.Config,
                            $"source '{spec.Name}': the keyboard language is not available on this host");
                        break;
                    }

                    source = new IntervalSource(spec.Name, spec.Interval, keyboardLanguage);
                    break;

                case "signal":
                    // No timer and no process: a slot the host fills when the signal
                    // arrives, and the reason the bar subscribes to that topic at all.
                    source = new SignalSource(spec.Name, spec.Argument);
                    break;

                default:
                    Log.Warn(LogCategory.Config, $"unknown source kind '{spec.Kind}' for '{spec.Name}'");
                    break;
            }

            if (source is null) continue;

            yield return source;

            // The history is a source beside the one it records, under the name a
            // sparkline reads; see HistorySource for why it is not kept by the widget.
            if (spec.History is { } history) yield return new HistorySource(source, history);
        }
    }
}
