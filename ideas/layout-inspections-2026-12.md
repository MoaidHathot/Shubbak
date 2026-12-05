# Layout undo and desktop inspections: verification

Windows x64, .NET 11.0.100. The original arrangement and drag baseline was 60 passing
cases. Undo uses live node ids rather than the named arrangement's app matcher. A
flat checkpoint records order, layouts and proportions without retaining window
objects; a workspace owns its checkpoint and the daemon reuses a scratch buffer.
Only explicit layout edits capture it. A repeated key uses its initial checkpoint.

## Cost of recording

One Release NativeAOT process, same command executor, recording off/on/on/off.
Each sample cycles the layout 100,000 times at 20 tiles or 50,000 at 80, after
warm-up. This isolates the core operation, not input-to-display latency.

| Tiles | Recording off | Recording on | Same gesture, recording on | Allocated per cycle, off / on |
|---|---:|---:|---:|---:|
| 20 | 35–53 ns | 395–398 ns | 42 ns | 64 / 64 B |
| 80 | 37–38 ns | 1,194–1,195 ns | 41–44 ns | 64 / 64 B |

In two samples, the managed heap retained 113,616–113,640 additional bytes after
editing 100 workspaces of 20 tiles each (16 bytes in each control). This is about
1.1 KiB per edited workspace in that workload, not whole-process working set.
The allocation comparison is a regression test in `LayoutUndoTests`.

## Desktop check

The published x64 CLI and daemon ran on a separate, non-input Win32 desktop, with
their own pipe, config, state, and two controlled windows. A process-only rule
also matched two untitled helper windows there; narrowing it by window class
matched exactly the two intended handles. Previewing a `close` rule with config
edits disabled preserved the file bytes and both windows. The CLI preserved an
Arabic rule name in redirected output. The same daemon explained a disarmed
shortcut, returned a labelled undo token and restored its previous split once.

`LayoutInspectionLifecycleTests` covers this workflow in the existing desktop test
harness. `InspectionRowsTests` verifies that a Dalil selection sends a read-only
request and displays its reply; `BindingExplanationTests` covers physical sides,
AltGr, release, mode and context decisions. Neither inspection adds a timer,
subscription or work to the keyboard callback or animation frame.
