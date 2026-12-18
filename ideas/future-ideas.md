# Future ideas for Shubbak, Taj, Dalil and Ayn

**Direction: a programmable, context-aware desktop environment for Windows.**
The opportunity is to make the four programs work together. When a call starts,
for example, the bar can show meeting controls and a shortcut can be disarmed.
The user should be able to find out why, change the policy and get their normal
desktop back when the call ends.

Start with the [top 20](#16-top-20-recommendations) for priorities, the
[roadmap](#15-recommended-roadmap) for sequencing or the [vision](#17-what-shubbak-should-become)
for the principles behind both.

## How to use this backlog

Keep the section numbers stable so issues and design notes can refer to an idea
such as **2.1**. As work starts, link the issue or design next to its heading;
when it ships, link the implementation and note any remaining scope. The roadmap
is a selection from the full inventory, not a release commitment.

All examples are **design sketches**, including commands, KDL, protocols and UI.
Some ideas extend existing capabilities or overlap current work. Check the
[changelog](../CHANGELOG.md), [configuration](../docs/configuration.md),
[Taj](../docs/taj.md), [Dalil](../docs/dalil.md), [Ayn](../docs/ayn.md) and
[extension guide](../docs/extending.md) before choosing a first slice. Build on
nested layouts, arrangements, layout undo, rule previews, shortcut explanations,
Taj groups and gradients, and Ayn's existing watchers.

| Area | Sections |
|---|---|
| Programs | [1 Shubbak](#1-shubbak), [2 Taj](#2-taj), [3 Dalil](#3-dalil), [4 Ayn](#4-ayn) |
| Working together | [5 Desktop workflows](#5-desktop-workflows), [6 Configuration](#6-configuration), [7 IPC and extensions](#7-scripting-ipc-and-ecosystem) |
| Windows support | [8 Platform](#8-platform-and-hardware-support), [9 Reliability](#9-reliability-diagnostics-and-performance), [10 Accessibility](#10-accessibility-and-internationalization) |
| Adoption and experiments | [11 Integrations](#11-developer-and-power-user-integrations), [12 Onboarding](#12-onboarding-documentation-and-adoption), [13 Longer-term ideas](#13-longer-term-ideas), [14 What to avoid](#14-what-to-avoid) |

## 1. Shubbak

### 1.1 Full session persistence and incremental restoration

**Very high priority.** Reuse the tree and ratio information captured by named
arrangements for optional automatic session recovery. Preserve nested containers,
layouts, split ratios, master counts, floating positions and sizes, focus history,
last active window per workspace, scratchpad assignments, fullscreen/maximized
states, monitor topology and workspace assignments alongside existing session data.

The important case is a reboot where applications return slowly and in a different
order. Reconstruct the desktop as windows arrive. Keep title information private,
match conservatively when windows look alike, and bound the restoration period.

```kdl
session {
    restore "full"
    save-on-change #true
    restore-floating-geometry #true
    restore-layouts #true
    restore-focus #true
    match-timeout "10m"
}
```

### 1.2 Desktop scenes

**Very high priority; potential flagship.** An arrangement describes a workspace;
a scene describes a whole working environment across monitors. Capture development,
writing, gaming, streaming, meetings, debugging, personal or laptop-only setups.

```kdl
scene "development" {
    workspace "Code" {
        monitor "main"
        arrangement "development"
        launch "devenv.exe"
        launch "wt.exe"
    }
    workspace "Reference" {
        monitor "left"
        launch "msedge.exe"
    }
    workspace "Communication" {
        monitor "right"
        launch "ms-teams.exe"
    }
    focus "Code"
}
```

```powershell
shubbak scene capture current
shubbak scene preview development
shubbak scene activate development
```

Reuse open windows, optionally launch missing applications and wait for them.
Preview changes, leave unrelated apps alone by default and undo layout changes.
Allow activation from Dalil, Taj, bindings and contexts. See 1.5 for undo limits.

### 1.3 Visual workspace overview

**High priority.** A keyboard-first take on Mission Control, GNOME Overview and
Task View. Show each monitor's named workspaces as cards with tile outlines,
icons and counts, including empty workspaces and a create action.

```text
Monitor 1
┌── 1: Code ────────┐  ┌── 2: Web ───────┐
│          │ Shell  │  │                 │
│ Editor   ├────────┤  │ Browser         │
│          │ Logs   │  │                 │
└──────────┴────────┘  └─────────────────┘
```

Navigate, type to search, select several windows, close or drag them between
workspaces, reorder workspaces, move them between monitors and preview layouts.
Start with the actual layout trees and app icons. Add live DWM thumbnails only
where reliable, retaining diagrams for cloaked or protected windows.

### 1.4 Visual container editing

Expose the hierarchy behind the tiles: for example, a horizontal root with an
editor on the left and a vertical terminal/browser pair on the right. Highlight
the selected container, label ratios and provide resize handles. Navigate parents,
siblings and children; change layout, rotate or mirror a subtree, extract a window
or swap whole subtrees. Preview the result, commit together or Escape to revert.

### 1.5 Multi-level undo and redo

Extend single-edit layout undo to bounded snapshots and semantic history. Include
cross-workspace moves, multi-window operations, workspace relocation, arrangements,
scene activation and named checkpoints. Preserve gesture grouping. Show timestamps,
targets and meaningful edits such as “Resize split to 65%” or “Move browser to 3”.
Closing applications and running external commands cannot generally be reversed.

```powershell
shubbak undo
shubbak redo
shubbak history --limit 20
```

### 1.6 Intelligent placement

Choose where new windows enter the tree. A small terminal should be able to open
without disrupting a carefully balanced editor/browser pair.

| Policy | Placement |
|---|---|
| `after-focused`, `before-focused` | Adjacent to the focused window |
| `largest` | Split the largest tile |
| `smallest-impact` | Minimize displacement of existing windows |
| `master`, `stack` | Become master or join a stack |
| `recent` | Return to the application's last position |
| `pointer`, `parent` | Follow the pointer's monitor or the owning application |
| `least-populated` | Use the least populated eligible workspace |

### 1.7 Window swallowing

A terminal launches a GUI such as Neovim; the GUI takes its tile. Closing it
restores the terminal in place. Support nesting and rules for parent, child,
process ancestry, class and workspace. Be conservative with reused processes.

### 1.8 First-class tabbed and stacked containers

Separate presentation from layout. Offer horizontal or vertical tab strips,
icons, custom names, middle-click close, drag between containers, tear off to a
tile, scroll and keyboard cycling, and hiding single-tab strips. Reuse Taj's
rendering and styling where practical. Useful for terminals, editors, docs and chat.

### 1.9 Additional layout models

Prioritize interaction models distinct from the existing eleven layouts. Explore
scrolling first, even if it needs a separate layout strategy.

| Model | Behaviour |
|---|---|
| Scrolling | A niri-inspired, effectively unbounded horizontal strip |
| Paper | Horizontally navigable columns with independent widths |
| Three-column | Center master and two side columns |
| Adaptive | Choose an arrangement from the available dimensions |
| Masonry | Pack according to preferred dimensions |
| Resizable grid | Explicit row and column proportions |
| Focus magnifier | Temporarily enlarge the focused tile |
| Picture-in-picture | Anchor auxiliary windows over main content |
| Custom zones | User-defined geometric regions |
| Accordion | Expand the focused window and keep others partially visible |

### 1.10 Smart window constraints

Handle applications that resist tiling. Support minimum, maximum and preferred
sizes, fixed-width sidebars, aspect ratios, per-app resize tolerances and overflow
policies. Explain impossible layouts and optionally float the offending window.

```kdl
rule {
    match { process "CalculatorApp.exe" }
    min-width 320
    max-width 500
    preferred-width 400
    aspect-ratio "3:4"
    overflow "float"
}
```

### 1.11 Floating windows

Snap to windows and monitor edges with configurable magnetic distance. Center on
parent or monitor, anchor to corners, support relative geometry and remember it
per monitor. Restore previous floating geometry after tiling. Add opacity, roll-up
to title bar and temporary peek-through.

```kdl
rule {
    match { process "CalculatorApp.exe" }
    float #true
    anchor "bottom-right"
    offset 24 24
    size 400 600
    remember-geometry #true
}
```

### 1.12 Named, launchable scratchpads

Summon a dropdown terminal without a separate utility. Launch on first use;
support per-monitor pads, groups, multiple windows, cycling, dedicated layouts,
optional focus-loss dismissal and restoring original placement on release.

```kdl
scratchpad "terminal" {
    launch "wt.exe"
    match { process "WindowsTerminal.exe" }
    position "top"
    width "90%"
    height "45%"
    hide-on-focus-loss #true
    animation "slide"
}
```

### 1.13 Monitor topology profiles

Extend monitor identity and hotplug handling with profiles such as `office`
(three displays), `home` (ultrawide and laptop) and `mobile` (laptop alone).
Remember workspace placement and order, layouts, floating geometry, gaps, bar
profiles, preferred focus monitor and per-monitor UI scaling preferences. Let
docks finish enumerating displays before moving everything.

### 1.14 Windows virtual desktops

**High priority, technically risky.** Investigate in stages: safe coexistence,
independent Shubbak workspaces per Windows desktop, following desktop changes,
then optional workspace-to-desktop mapping. Public APIs are limited; isolate
undocumented dependencies, make them optional and check Windows versions.

### 1.15 Command vocabulary

Check equivalents first. Favor consistent names, composition and discoverability.

```text
focus-last                 focus-history                focus-next-urgent
focus-largest              focus-by-process             focus-or-launch
move-to-last-workspace     move-to-next-empty-workspace move-to-workspace-and-follow
workspace-back-and-forth   workspace-next-occupied      workspace-next-empty
workspace-rename           workspace-swap
container-promote          container-demote             container-flatten
container-mirror           container-rotate             container-extract
resize-to-percent          resize-to-pixels
swap-with-master           swap-with-last
hide-others                show-others                  toggle-zen
toggle-presentation
```

## 2. Taj

Aim to cover the needs of users who would otherwise install a dedicated bar such
as YASB. Keep the primitive, template and external-source model.

### 2.1 Popovers and interactive flyouts

**Very high priority; first choice for Taj.** Click a widget to open a panel
anchored to it. An audio flyout could show a 73% slider, a selectable list of
speakers, headphones and monitor audio, and a microphone mute control.

Reuse primitives before adding specialized widgets. Other panels: calendar,
mixer, playback, battery, network, performance, workspace previews, window lists,
notifications, clipboard history, contexts, weather and script-generated menus.

```kdl
popover "system" {
    width 320
    text template="System"
    text template="CPU: {{ cpu }}%"
    sparkline source="cpu"
    text template="Memory: {{ memory }}%"
    meter source="memory"
}
icon name="system" on-click="popover system"
```

### 2.2 Additional primitives

Start with `list`, `stack`, `slider` and `image` for popovers.

| Primitive | Purpose |
|---|---|
| `image` | Local images, app artwork and album covers |
| `button`, `toggle`, `slider` | Explicit actions, boolean state and numeric controls |
| `separator`, `stack`, `grid` | Dividers, vertical and two-dimensional composition |
| `list`, `menu` | Dynamic collections and action menus |
| `progress`, `ring`, `chart` | Linear progress, circular meters and multiple series |
| `badge` | Notification counts and indicators |
| `calendar`, `textbox` | Date selection, search and interactive input |

### 2.3 Native Windows sources

Use Ayn or lightweight external providers as appropriate. Opt in, share readings
across monitors and sample expensive metrics only on demand.

| Source | Readings |
|---|---|
| CPU and memory | Usage, frequency, process count; used, available and committed memory |
| GPU | Usage, VRAM and temperature where available |
| Network and Wi-Fi | Adapter, IP, connection, rates in both directions, SSID and strength |
| Battery and power | Percentage, charging, remaining time estimate, power mode and source |
| Audio and microphone | Volume, endpoint, mute, mic level and active capture |
| Bluetooth | Devices, connections and battery where available |
| Storage | Free space, read/write activity |
| Media | Title, artist, artwork and playback state |
| Language | Active keyboard layout and input language |
| Windows | Notification state and Do Not Disturb |
| Time | Multiple clocks and time zones |

### 2.4 System tray

**High priority; investigate feasibility first.** Windows lacks a clean public
interface for hosting arbitrary tray icons. Start with access to native overflow.
Explore icon display, filtering, ordering, hiding, expandable overflow, original
context menus, badges where available and recovery after Explorer restarts.

### 2.5 Task-list widget

Offer a taskbar alternative alongside the minimalist bar. Show current-workspace
or all managed windows, app groups and icons, active, urgent, progress and minimized
states. Middle-click to close, right-click for actions, drag to reorder or move
onto workspaces, hover for thumbnails.

### 2.6 Workspace miniatures

Draw each workspace's tile geometry beside or instead of its number or name,
without continuous screen capture. Optionally add app icons, focused tile,
floating windows, fullscreen and urgency. Expand on hover into an interactive preview.

### 2.7 Responsive layouts and overflow

Extend shrinking zones with explicit priorities. Remove optional padding first,
then switch to compact templates, collapse groups, hide low-priority widgets and
move overflow into a popover. Test laptops, portrait displays and mixed DPI.

```kdl
text template="{{ media.title }}" {
    priority 20
    compact-template="{{ media.artist }}"
    overflow "hide"
}
text template="{{ battery }}%" {
    priority 100
    overflow "keep"
}
```

### 2.8 Multiple bars per monitor

Combine a top information bar, bottom taskbar, left workspace dock and right
system monitor independently per display. Support vertical, floating, partial-width
and centered bars, independent work-area reservation, auto-hide, edge or key reveal,
workspace visibility and fullscreen policies.

### 2.9 Restrained transitions

Slide the active workspace indicator, interpolate meters and graphs, transition
hover and colors, animate popovers, widget insertion/removal and counts, and offer
marquee text. Respect reduced motion and stop timers when nothing changes.

### 2.10 Shared theme system

Share named colors, fonts, spacing and radii across Taj, Dalil, borders, overview,
container editing, popovers, notifications and switchers.

```kdl
theme "midnight" {
    colors {
        background "#16161e"
        surface "#24283b"
        foreground "#c0caf5"
        muted "#565f89"
        accent "#7aa2f7"
        success "#9ece6a"
        warning "#e0af68"
        danger "#f7768e"
    }
    fonts {
        regular "Segoe UI Variable"
        mono "Cascadia Mono"
        icons "Symbols Nerd Font"
    }
    radius 8
    spacing 6
}
```

Ship polished defaults. Support Windows accent, light/dark and high-contrast
variants, automatic and runtime switching, inheritance, previews and per-monitor overrides.

## 3. Dalil

Build a keyboard-first desktop control center on existing search, inspection,
multi-selection, actions, binding explanations and completion.

### 3.1 Application launcher

**Very high priority.** Search Start Menu entries, packaged apps, PATH executables,
custom apps, Settings pages, Control Panel, registered URI handlers and recents.
For `vis`, distinguish Visual Studio, its installer, VS Code and the running Code
window on workspace 2. Focus, launch, start another instance, open the containing
folder or launch directly onto a workspace or scratchpad.

### 3.2 Universal search providers

Use a versioned, out-of-process JSON protocol with asynchronous streaming,
cancellation, timeouts, icons, secondary actions, previews and configurable ranking.
Require explicit opt-in before sending arbitrary search input to a provider.

| Search area | Example queries |
|---|---|
| Apps, files and folders | `Visual Studio`, `file: report.pdf`, `folder: projects` |
| Calculator and units | `= 1920 / 3`, `= 36 km to miles` |
| Web and bookmarks | `web: .NET 11`, `bookmark: github` |
| Clipboard | `clip: deployment` |
| Processes, services and settings | `process: dotnet`, `service: spooler`, `settings: bluetooth` |
| Emoji, symbols and colors | `emoji: smile`, `symbol: arrow`, `color: #7aa2f7` |
| Development | `repo: shubbak`, `ps: Get-Date`, `ssh: server` |
| Desktop | `context: meeting`, `scene: coding` |

### 3.3 Action menus

Show everything applicable to the selected result, with shortcuts and target
details. For a window on workspace 2, monitor 1: focus (Enter), move to workspace
(M) or monitor (D), float (F), fullscreen (X), scratchpad (S), tag (T), inspect
(I), create rule (R), copy information (C) or close (Del).

### 3.4 Preview pane

Beside the results show a window preview and workspace, monitor, layout, tags and
matching rule location. Also preview layout, workspace and arrangement diagrams,
files, images, configuration docs, commands, shortcut explanations, context
activation reasons and themes.

### 3.5 Interactive command construction

Type `> move`, choose “Move window to workspace…”, select the window, select the
workspace, answer “Follow the moved window?” and see the equivalent CLI command.
Teach the command protocol and configuration through everyday use.

### 3.6 Window switcher

Make an Alt+Tab alternative a Dalil interaction mode. Offer MRU, current workspace,
monitor, all workspaces or current application scope, grouping, thumbnails, compact
icons or vertical list, search while switching, modifier-release acceptance and
Escape to restore previous focus.

```kdl
switcher {
    scope "all-workspaces"
    order "mru"
    style "thumbnails"
    group-by-application #false
}
```

### 3.7 Which-Key and chord discovery

After a configurable delay, show valid continuations of a prefix, generated from
effective bindings, active modes and contexts. Reuse `explain-key` information.

```text
Super+Space       w Windows    l Layouts    m Monitors    s Scratchpads
                  a Arrangements  c Contexts  t Themes    ? All bindings
Super+Space → l   h Horizontal split   v Vertical split   r Rotate container
                  e Equalise           u Undo layout
```

### 3.8 Search improvements

Extend fuzzy matching and Arabic normalization with layout-independent matching,
Arabic ↔ English wrong-keyboard correction, transliteration, typo tolerance,
initialisms, aliases, synonyms, pins, negative terms and structured filters.
Examples: `code @work`, `terminal #3`, `chrome -youtube`, `monitor:left browser`,
`tag:development`, `state:floating`, `process:dotnet`.

### 3.9 Clipboard history

Optional text and image history, search, pins, plain-text paste, multiple selected
entries, quick transformations, retention, app exclusions and private/memory-only
mode. Exclude sensitive formats by default and honor Windows history exclusions
where available.

### 3.10 Calculator and transformations

Optional first-party providers: arithmetic (`= 1920 * 1080`), hex (`= 0xFF`),
units (`= 128 GiB to MiB`), percentages (`= 15% of 3500`), date math (`= now + 3 days`),
time zones (`= 14:00 UTC to local`), UUIDs, timestamps, Base64, JSON formatting,
URL encoding and `camelCase`/`snake_case` conversion.

## 4. Ayn

Keep machine observation in Ayn and desktop policy in configuration. The question
is what is happening on the machine and how the desktop should respond.

### 4.1 Additional watchers

Extend camera, microphone, screen capture, audio, power and theme observation.

| Area | Facts and values | Uses |
|---|---|---|
| Connectivity | Internet availability, network connection, Wi-Fi SSID, Ethernet, VPN, metered status, network category, Bluetooth connection | Offline, home, office, docked, work and public-network privacy profiles; reduce background activity |
| Hardware | Specific USB devices, external keyboard or mouse, headset, external GPU, battery saver, charging, display orientation, tablet posture | Dock detection, input preferences, communication, performance, power, portrait and touch profiles |
| Windows session | Locked, RDP active, remote session connected, Do Not Disturb, focus session, idle duration, high contrast, reduced motion, input language | Hide sensitive information, reduce effects, quiet or away mode, accessibility, keyboard indicators |
| Media and audio | Playing, paused, track, artist, volume, playback app, endpoint change, headphones disconnected | Show or collapse controls, display track and volume, app-aware behavior, notify or optionally pause |
| Time | Work hours, weekends, sunrise/sunset, scheduled intervals, calendar meetings | Work/personal profiles, appearance, focus timers and meeting preparation |

Keep calendar integration in an optional provider because accounts, connectivity
and private data need their own handling.

### 4.2 Context expressions

Investigate typed conditions: booleans, numeric comparisons, string equality,
patterns, time ranges, duration, activation/deactivation delays, cooldowns and
hysteresis. For example, disable animations on battery below 25%; a separate
low-battery condition might enter below 20% and clear above 25% to avoid flapping.

```kdl
context "battery-saving" {
    when {
        context "on-battery"
        value "battery-percent" less-than=25
    }
    animation { enabled #false }
}
context "low-battery" {
    when { value "battery" below=20 }
    deactivate-above 25
}
```

### 4.3 Context timeline

Expose recent transitions and their effects through Dalil and `shubbak contexts --history`.
Explain what happened thirty seconds ago as well as what holds now.

```text
14:30:01  + headset-connected       Ayn
14:30:04  + microphone-in-use       Ayn
14:30:05  + meeting                 Derived
14:30:05    Alt+F4 disabled; Taj profile changed to meeting
14:42:19  - microphone-in-use       Ayn
14:42:20  - meeting                 Derived
14:42:20    Original bindings restored
```

### 4.4 Provider health

`shubbak ayn status` should list provider, state or reading, last change and
subscriber count (e.g. battery 84%, updated one minute ago, one subscriber).
Distinguish false, unknown, disabled, unsupported, permission denied, unavailable,
stale and failed. An unavailable microphone watcher cannot prove the mic is unused.

### 4.5 Context simulation

```powershell
shubbak simulate --context meeting
shubbak simulate --battery 15
shubbak simulate --monitor-disconnected left
```

Show affected contexts, bindings, rules, workspace moves, Taj widgets and commands
without changing the desktop or executing external commands.

## 5. Desktop workflows

### 5.1 Meeting mode

Ayn observes Teams using the microphone. A meeting context expands Taj controls,
disarms selected destructive shortcuts, reduces notifications, promotes meeting
actions in Dalil and starts a timer. Sharing adds the privacy context. Restore
normal behavior when the call ends. Only show recording, camera and mute indicators
backed by reliable facts; app-specific states may require dedicated integrations.

### 5.2 Presentation and privacy mode

On observed capture, optionally hide Taj titles, sensitive widget values, media
details and clipboard history. Redact notifications, exclude selected Dalil previews,
reduce animation, simplify the theme and move sensitive apps to another workspace.
These conveniences cannot guarantee what sharing software captures.

### 5.3 Gaming mode

For fullscreen games or configured processes, suspend selected bindings, selectively
pass through Windows shortcuts, hide Taj, suppress overlays, stop unnecessary sampling,
reduce IPC and animation, and optionally suspend game management. Distinguish exclusive
and borderless fullscreen where possible. Restore the desktop on exit.

### 5.4 Focus or Zen mode

`shubbak zen` temporarily enlarges the current window, hides unrelated windows,
collapses Taj, suppresses nonessential widgets, optionally dims surrounding windows,
limits distractions and starts a focus timer with remaining time on Taj. Restore on exit.

### 5.5 Follow-me desktop

Connect the office dock to activate the office scene, disconnect to restore laptop
mode, then connect the home ultrawide to activate the home scene. Combine topology
profiles, scenes and contexts so changing locations does not require manual rebuilding.

### 5.6 Unified desktop inspector

Extend window inspection to workspaces, monitors, widgets, signals, contexts,
bindings, rules, arrangements and sources. Show value, origin, configuration file
and line, matching conditions, effective overrides, recent changes, dependencies
and related actions.

```text
Battery widget · Laptop profile · Right zone
Source battery → Ayn → 83 (updated 42 seconds ago)
Template {{ battery }}% · Visible · config.kdl:241

Why is Calculator floating?
CalculatorApp.exe matched rule 14 → float
Context mobile overrides dimensions → Laptop monitor
```

### 5.7 Unified notifications and on-screen display (OSD)

```powershell
shubbak notify "Build finished"
shubbak osd volume 75
shubbak osd workspace "Development"
```

Cover volume, mic mute, workspace/layout changes, modes, config errors, context
activation, window moves, scripts and battery warnings. Configure position, duration,
theme, monitor, animation, history, replacement IDs, grouping and suppression.
Repeated volume changes should update one display rather than stack notifications.

## 6. Configuration

### 6.1 Modular configuration

Check existing loader support before extending composition. Support dotfiles,
shared themes and app rules, local overrides, work/personal and machine-specific setups.
Require deterministic ordering, cycle detection, precise source locations,
dependency-aware reloads and atomic validation of the complete configuration.

```kdl
include "theme.kdl"
include "bindings.kdl"
include "rules/*.kdl"
include "taj.kdl"
include "dalil.kdl"
include "ayn.kdl"
include-optional "local.kdl"
```

### 6.2 Variables and reusable definitions

Share common binding and appearance values with simple, statically checkable definitions.

```kdl
variables {
    mod "alt"
    terminal "wt.exe"
    editor "code.exe"
    gap 8
    accent "#7aa2f7"
}
```

### 6.3 Named command sequences

Generalize named actions across components. Support sequential and appropriate
parallel execution, waiting for matching windows, conditions, timeouts, stop-on-error
and reusable arguments.

```kdl
action "start-development" {
    command "workspace Code"
    command "layout columns"
    spawn "wt.exe"
    spawn "code.exe"
    command "focus master"
}
```

### 6.4 Configuration diff and preview

`shubbak check-config --diff` should show the practical effect of a reload:

```diff
+ Alt+Shift+Enter → launch terminal
- Alt+F4 → close
~ Development → Monitor 2
+ 3 new rules
~ 1 existing rule changed
~ Taj default height: 32 → 36
+ Context Gaming
```

Also explore `shubbak config effective`, `config defaults`, `config explain animation.duration`,
`config validate --strict` and `config migrate` using the current validator.

### 6.5 Editor support and language server

**Very high adoption priority.** Offer completion, validation, hover docs, go to
definition, references, rename for contexts/actions/signals, color previews, command
completion, formatting, quick fixes and migration of deprecated settings. Use the
running daemon for optional process, class and monitor completions when writing rules.
Target VS Code, Neovim, Helix, Zed and Visual Studio where LSP integration permits.

### 6.6 Configuration recorder

Between `shubbak record begin` and `shubbak record end`, capture interactive changes
such as floating geometry, rules, workspace arrangements, bar customization, monitor
assignments, layouts and bindings. Produce reviewable KDL snippets without requiring
a full graphical editor.

## 7. Scripting, IPC and ecosystem

### 7.1 First-class SDKs

Prioritize PowerShell and Python very highly, continue the existing C#/.NET
`Shubbak.Ipc` client, prioritize TypeScript highly and consider Rust, Go and Lua
next. Share protocol definitions where practical. Make PowerShell feel native:

```powershell
Get-ShubbakWindow |
    Where-Object ProcessName -EQ 'msedge' |
    Move-ShubbakWindow -Workspace 'Web'

Register-ShubbakEvent -Topic WindowCreated -Action {
    param($Window)
    Write-Host $Window.Title
}
```

### 7.2 Richer IPC queries

```powershell
shubbak query windows --workspace Code
shubbak query windows --floating
shubbak query windows --process msedge.exe
shubbak query containers --focused
shubbak query tree --json
shubbak query monitors --json
```

Add filtering, field selection, stable IDs, structured errors, batches, correlation
IDs, expected revisions, capability negotiation and event sequence numbers.
Prioritize snapshot-plus-subscription, reconnection and resynchronization for
external bars, extensions and dashboards.

### 7.3 Atomic command batches

`shubbak batch --file desktop.json` groups compatible operations. Move three windows,
change a container layout, resize two splits and focus the editor with a single
layout computation and render, avoiding intermediate visual states.

### 7.4 Structured signals

Keep `signal music "Artist - Song"` simple and compatible. Optionally publish:

```json
{
  "name": "media",
  "value": {
    "artist": "Artist",
    "title": "Song",
    "duration": 253,
    "position": 42,
    "playing": true
  }
}
```

Taj could render `text template="{{ media.artist }} — {{ media.title }}"`.
Support typed values, collections, dynamic lists, freshness and atomic updates of
related fields for external widgets.

### 7.5 Extension manifests

Standardize descriptions for out-of-process extensions.

```kdl
extension "media-controls" {
    executable "shubbak-media.exe"
    version "1.0.0"
    provides {
        signal "media"
        context "media-playing"
        action "media-next"
        action "media-previous"
    }
}
```

Candidates: Spotify, GitHub notifications, weather, Pomodoro, Git status, builds,
Home Assistant, calendars, Twitch, Docker, WSL, Kubernetes, CI/CD and custom metrics.

### 7.6 Community application compatibility database

Curate recipes for Visual Studio, Windows Terminal, Office, Teams, Discord, Steam,
JetBrains IDEs, Adobe, Electron, browsers, WSLg, Remote Desktop, PowerToys, system
dialogs, installers and games. Include management policy, classes, floating dialogs,
minimum sizes, resize behavior, limitations and version-specific workarounds.
Expose `shubbak apps list`, `apps preview` and `apps explain devenv.exe`. Show
exactly which compatibility rules affected each window.

## 8. Platform and hardware support

| Area | Improvement or investigation |
|---|---|
| Windows 10 and 11 | Graceful degradation on 10; native appearance, settings and shell integration on 11 |
| ARM64 | Dedicated latency and performance measurements |
| Ultrawide and portrait | Scrolling, centered masters, logical regions and orientation-aware layouts |
| Mixed DPI and refresh rates | Continuous movement across scale factors and per-display animation scheduling |
| HDR | Consistent bar and overlay colors |
| Touch, pen and precision touchpads | Larger targets, window manipulation, workspace and overview gestures where available |
| Remote Desktop | Session-aware effects, topology and DPI reconciliation |
| Hyper-V, WSLg, Windows Sandbox | VM-specific behavior, Linux GUI identification, better sandbox isolation and identification |
| Multiple GPUs and docks | Robust topology handling and debounced restoration |
| Explorer restart | Recover shell integrations automatically |
| Sleep, hibernate, wake and unlock | Reconcile state and allow delayed app and monitor restoration |
| Elevated applications | Clear UIAccess diagnostics |
| Virtual desktops | Compatibility and optional integration (1.14) |
| Auto-hide taskbar | Correct work-area calculation |

### 8.1 Logical monitors

Divide a physical panel into independently managed regions. For example, split a
5120 × 1440 super-ultrawide into 1280 × 1440, 2560 × 1440 and 1280 × 1440 regions.
Give each its own workspaces, layout, Taj instance or zone, focus history, gaps
and fullscreen policy.

## 9. Reliability, diagnostics and performance

### 9.1 Desktop flight recorder and replay

Optional bounded in-memory history with timestamps. `shubbak trace start` and
`shubbak trace stop --output issue.json` could capture a sequence like:

```text
14:32:01.001  Window created
14:32:01.004  Rule evaluated
14:32:01.005  Workspace selected
14:32:01.006  Layout computed
14:32:01.008  Position requested
14:32:01.026  Application resized itself
14:32:01.031  Reconciliation scheduled
```

Replay sanitized event sequences deterministically against the managed core so
contributors can reproduce bugs without the original hardware or applications.

### 9.2 Performance dashboard

`shubbak performance` should show median, P95 and P99 for keyboard processing,
command dispatch, layout computation, window positioning, IPC roundtrip, Taj rendering
and Dalil search. Include memory, GDI/USER handles, active animations, missed frames,
queue depth, coalesced/dropped events, per-source cost, reconciliation frequency,
subscriber health, positioning retries, GC and allocations where applicable.
Collect expensive measurements only on request.

### 9.3 Explain unexpected behavior

Extend `shubbak explain` to `focus`, `placement`, `window-move`, `workspace-switch`,
`monitor`, `context meeting` and `widget battery`. Explain focus theft, moves,
workspace switches, unexpected floating, missing widgets, stopped bindings and
workspaces appearing on the wrong display.

### 9.4 Safe startup and recovery

Explore `shubbak start` flags `--safe-mode`, `--last-known-good`, `--no-companions`,
`--no-rules` and `--no-animations`. Build on existing restore and window recovery:
last-good snapshots, config rollback, startup crash-loop detection, independent
companion restart with backoff, Explorer recovery, explicit recovery status and
quarantine of incompatible sessions.

### 9.5 Automated compatibility testing

Create a Windows app harness that changes titles after creation, turns splash screens
into main windows, ignores dimensions, repeatedly repositions, creates dialogs before
owners, disappears temporarily, recreates HWNDs, switches fullscreen/borderless,
stalls during positioning and bursts hundreds of windows. Simulate monitor disconnect
mid-animation and DPI change mid-drag.

Combine with property-based layout tests, random command sequences, session round
trips, event replay, long-running soak tests, GDI/USER leak detection and regression budgets.

### 9.6 Idle resource budgets

Set measurable goals for every process. Prefer event-driven observation, avoid
unnecessary periodic work, unchanged Taj redraws, inactive animation timers,
unconsumed expensive sources and irrelevant layout calculations. Bound queues
and caches. Track long-run memory and handles. Publish measured results.

## 10. Accessibility and internationalization

**Accessibility.** Expose UI Automation trees in Taj and Dalil. Test Narrator and
NVDA, full keyboard access, high contrast, reduced motion, adjustable text scaling,
non-color focus indicators, minimum interaction target sizes, screen-reader workspace
announcements, accessible layout descriptions, Sticky Keys and color-blind-friendly themes.

**Internationalization.** Make Arabic a first-class language alongside English and
welcome community translations. Support full RTL interfaces, bidirectional text,
mixed Arabic/Latin titles, configurable numeral systems, localized dates and times,
mixed-script font fallback, CJK input methods, keyboard layout switching and physical
versus logical keybindings. Build on Dalil's existing Arabic search support.

## 11. Developer and power-user integrations

Prefer optional providers and extensions for application-specific features.

| Integration | Capability |
|---|---|
| Neovim | Seamless navigation between editor splits and desktop tiles |
| VS Code | Project-aware workspaces |
| Visual Studio | Solution-aware placement and debugging contexts |
| Windows Terminal | Profile-aware launching and scratchpads |
| WezTerm | Pane-to-window navigation |
| WSL | Distribution-aware launching |
| Git | Active branch and repository status in Taj |
| GitHub and GitHub Actions | Pull requests, notifications and build status |
| Docker | Container status and actions |
| PowerToys | Compatibility with Run, Awake and FancyZones |
| Stream Deck | Workspace and scene buttons |
| Home Assistant | Desktop contexts and physical controls |
| OBS | Scene-aware presentation and streaming modes |
| Everything | Fast file search through Dalil |
| WinGet | Application discovery and installation information |

**Navigation example:** Alt+H moves to the Neovim split on the left if one exists.
At the editor's edge the same shortcut focuses the Shubbak window to the left.

## 12. Onboarding, documentation and adoption

### 12.1 First-run setup

Optional `shubbak init` wizard: choose modifier (Alt, Win, Ctrl+Alt or custom),
navigation (Vim H/J/K/L, arrows or custom), desktop style (minimal, balanced or
information rich), Taj, Dalil, Ayn and startup with Windows. Generate a commented
configuration users can learn from and edit.

### 12.2 Configuration presets

Ship complete examples with screenshots and documented bindings: Minimal,
Windows-native, Developer, Vim-centric, Laptop, Ultrawide, Multi-monitor, Gaming,
Accessibility, Catppuccin, Tokyo Night, Nord, Gruvbox and Dracula. Later add a
community theme gallery.

### 12.3 Migration tools

Explore `shubbak migrate --from komorebi`, `--from glazewm` and `--from yasb`.
Convert bindings, workspace names, monitor assignments, window rules, gaps, layout
preferences and themes on a best-effort basis. Report what translated and what needs
manual attention.

### 12.4 Documentation website and demos

Prioritize replacing the README screenshot/clip placeholder. Use short videos or
GIFs to demonstrate installation, management, nested layouts, animations, Taj styling,
Dalil interactions, automatic meeting mode, multi-monitor docking, inspection and
configuration examples. Publish measured performance and comparisons with other
Windows window managers.

### 12.5 Configuration playground

Standalone tool or website to paste KDL and preview Taj, themes, layouts, workspace
indicators, gradients, borders, spacing and popovers at different resolutions. Use
simulated data and reuse pure layout calculations where possible.

## 13. Longer-term ideas

### 13.1 Project-aware workspaces

`shubbak project open Shubbak` creates a workspace, opens the repository and preferred
editor, starts a terminal in the repo, opens relevant documentation, restores the
project layout, displays its Git branch in Taj and remembers project windows. Only
use project-specific desktop configuration that the user has explicitly trusted.

### 13.2 Workspace templates

Describe abstract roles rather than previously open windows so layouts travel
between users and machines. Other roles: documentation, communication, debugger,
database and preview.

```kdl
workspace-template "development" {
    layout "columns"
    slot "editor" { width "65%" }
    slot "terminal" { height "40%" }
    slot "browser" { height "60%" }
}
```

### 13.3 Application roles

Define application categories once and reuse them across rules, scenes, search,
workspace templates, placement, contexts and Taj widgets.

```kdl
role "browser" {
    process "msedge.exe"
    process "chrome.exe"
    process "firefox.exe"
    process "brave.exe"
}
role "terminal" {
    process "WindowsTerminal.exe"
    process "wezterm-gui.exe"
    process "alacritty.exe"
}
rule {
    match { role "browser" }
    workspace "Web"
}
```

### 13.4 Local adaptive suggestions

Optionally detect repeated manual actions with bounded local history, without a cloud
service or LLM. “You moved Windows Terminal to workspace 2 on 17 occasions. Create a
workspace rule?” Offer Preview, Create and Dismiss. Suggest a monitor profile for a
layout repeatedly restored after docking. Always require confirmation to create rules.

### 13.5 Live layout laboratory

`shubbak layout playground` adds simulated windows, varies monitor sizes, and lets
users experiment with nested layouts and ratios. Export an arrangement or configuration.
Use it to develop and compare layout algorithms as well.

## 14. What to avoid

| Direction | Reason |
|---|---|
| In-process third-party plugins | Preserve isolation, stability and NativeAOT compatibility |
| Electron-based companions | Keep deployment and resource costs low |
| General-purpose scripting inside KDL | Retain simple semantics and static validation |
| Mandatory accounts or cloud-dependent core features | Preserve privacy and offline reliability |
| Hundreds of hardcoded Taj widgets | Compose primitives and external sources instead |
| Unbounded monitoring in Ayn | Respect privacy, CPU use and complexity limits |
| Moving machine observation into the WM | Preserve component boundaries |
| Widespread reliance on undocumented Windows APIs | Limit version-dependent maintenance |
| Automation users cannot explain | Keep the cause of each decision visible |
| Heavy default animations | Protect input responsiveness |
| Mandatory graphical settings application | Keep configuration authoritative |
| A permanent companion process for every idea | Reuse existing components and run optional work on demand |

## 15. Recommended roadmap

Sequence work by everyday usefulness, shared foundations, flagship workflows and
then ecosystem reach. Impact and effort are relative estimates from the proposal,
pending an implementation audit. Section numbers refer to the inventory above.

### Phase 1 — Make everyday use excellent

| Feature | Section | Impact | Effort |
|---|---|---|---|
| Which-Key binding hints | 3.7 | Very high | Medium |
| Multi-level undo/redo | 1.5 | High | Medium |
| Dalil application launcher | 3.1 | Very high | Medium |
| Dalil action menus | 3.3 | High | Medium |
| Configuration includes | 6.1 | High | Medium |
| Taj responsive overflow | 2.7 | High | Medium |
| Layout constraint handling | 1.10 | High | High |
| Expanded scratchpads | 1.12 | High | Medium |
| First-run configuration presets | 12.1–12.2 | High | Low–Medium |
| README screenshots and demonstrations | 12.4 | Very high | Low |
| Community compatibility database | 7.6 | High | Medium |

### Phase 2 — Make the desktop cohesive

| Feature | Section | Impact | Effort |
|---|---|---|---|
| Shared theme system | 2.10 | Very high | Medium–High |
| Taj popovers | 2.1 | Very high | High |
| Ayn volume and media sources | 2.3, 4.1 | High | Medium |
| Additional Ayn watchers | 4.1 | High | Medium |
| Unified OSD | 5.7 | High | Medium |
| Dalil preview pane | 3.4 | High | Medium–High |
| Context timeline | 4.3 | High | Medium |
| Configuration diff | 6.4 | High | Medium |
| Full session persistence | 1.1 | Very high | High |
| Monitor profiles | 1.13 | Very high | High |

### Phase 3 — Flagship functionality

| Feature | Section | Impact | Effort |
|---|---|---|---|
| Desktop scenes | 1.2 | Very high | High |
| Visual workspace overview | 1.3 | Very high | High |
| Visual container editing | 1.4 | Very high | High |
| Logical monitors | 8.1 | High | High |
| Scrolling layout | 1.9 | Very high | Very high |
| Window switcher | 3.6 | High | High |
| Workspace miniatures | 2.6 | High | Medium |
| Dalil provider API | 3.2 | Very high | High |
| Structured signals | 7.4 | High | Medium–High |
| Configuration language server | 6.5 | Very high | High |

### Phase 4 — Ecosystem and advanced integration

| Feature | Section | Impact | Effort |
|---|---|---|---|
| PowerShell and Python SDKs | 7.1 | High | Medium |
| Extension manifests | 7.5 | High | Medium |
| Application migration tools | 12.3 | High | High |
| Community theme gallery | 12.2 | High | Medium |
| System tray investigation | 2.4 | High | Very high |
| Windows virtual desktops | 1.14 | High | Very high |
| Touch and gesture integration | 8 | Medium | High |
| Project-aware workspaces | 13.1 | High | High |
| Desktop event replay | 9.1 | Very high for reliability | High |
| Configuration playground | 12.5 | Medium | High |

## 16. Top 20 recommendations

This ranks the most valuable outcomes. The roadmap above also weighs effort and
sequencing, so the highest-ranked idea may come after smaller improvements.

| Rank | Feature | Component |
|---|---|---|
| 1 | [Full session persistence and incremental restoration](#11-full-session-persistence-and-incremental-restoration) | Shubbak |
| 2 | [Interactive popovers](#21-popovers-and-interactive-flyouts) | Taj |
| 3 | [Application launcher](#31-application-launcher) | Dalil |
| 4 | [Which-Key and chord discovery](#37-which-key-and-chord-discovery) | Dalil / Shubbak |
| 5 | [Desktop scenes](#12-desktop-scenes) | Suite |
| 6 | [Visual workspace overview](#13-visual-workspace-overview) | Suite |
| 7 | [Shared themes and design tokens](#210-shared-theme-system) | Suite |
| 8 | [Visual container editing](#14-visual-container-editing) | Shubbak |
| 9 | [Media, volume and connectivity integration](#41-additional-watchers) | Ayn |
| 10 | [Multi-level undo and redo](#15-multi-level-undo-and-redo) | Shubbak |
| 11 | [Action menus](#33-action-menus) and [preview panes](#34-preview-pane) | Dalil |
| 12 | [Monitor topology profiles](#113-monitor-topology-profiles) | Shubbak |
| 13 | [Configuration language server](#65-editor-support-and-language-server) | Tooling |
| 14 | [Scrolling layout](#19-additional-layout-models) | Shubbak |
| 15 | [Context timeline](#43-context-timeline) and [simulation](#45-context-simulation) | Ayn / Shubbak |
| 16 | [Workspace layout miniatures](#26-workspace-miniatures) | Taj |
| 17 | [Named, launchable scratchpads](#112-named-launchable-scratchpads) | Shubbak |
| 18 | [External search providers](#32-universal-search-providers) | Dalil |
| 19 | [Logical monitors](#81-logical-monitors) | Shubbak |
| 20 | [Desktop event recording and replay](#91-desktop-flight-recorder-and-replay) | Diagnostics |

## 17. What Shubbak should become

> A programmable, context-aware desktop environment for Windows.

| Component | Responsibility |
|---|---|
| Shubbak | Organize windows and workspaces |
| Taj | Present desktop information |
| Dalil | Help users discover and perform actions |
| Ayn | Observe the machine and supply facts about its environment |
| CLI | Let users and scripts control the desktop |
| IPC | Connect the components and external clients |
| Configuration | Express user preferences and policies |

Five principles for every feature:

1. Everything is configurable.
2. Everything is discoverable.
3. Everything is explainable.
4. Everything reasonably reversible can be undone.
5. Nothing consumes significant resources when it has nothing to do.

**Explainability is the strongest potential advantage.** When a window moves, a
user should be able to see why it tiled, why it landed there, which rule won,
whether a context changed the active bindings, what triggered the rearrangement
and how to reverse it. Apply that standard across all four programs.
