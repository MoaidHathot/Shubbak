# Resident performance follow-up

Baseline: `e816650`, SDK 11.0.100, Windows x64. Keep the v2 wire contract,
the .NET 10 IPC asset, window ownership, foreground behavior and input delivery.

## Plan and gates

1. Freeze a native baseline and run the existing tests. Reproduce duplicate Taj
   samples with a real pipe and two displays, including equal successive values.
2. Remove whole-line transcoding on IPC reads. Check framing, buffer ownership,
   subscription handoff, cancellation, and large replies on both TFMs. Compare a
   separate request-only fast path using the same NativeAOT probe and workload.
3. Give Dalil fresh rows independently of icon latency, with visible-first,
   bounded work and stale completion protection. Check the expanded catalogue
   against both original filters; it must not change the ordinary list.
4. Remove transient pixel arrays on decode and paint. Preserve exact BGRA,
   clipping, alpha and scaling; bound retained scratch/cache memory.
5. Remove hidden palette timeout wakes and unrelated Ayn source reads. Preserve
   foreground recovery, registry re-arming, device changes and reload semantics.
6. Eliminate redundant config reads/parses without changing diagnostics or
   replacing the last good settings. Run integrated correctness, packaging and
   equal-work/tail/resource checks, and document costs as well as improvements.

Compare Release/NativeAOT binaries on the same machine and desktop. Keep
allocation rate, GC counts, CPU, private memory, working set and visible delivery
as separate observations. Raw local evidence: `artifacts/lean-dec04/`.

## Step reviews

- **Baseline and Taj.** Original binaries built from a detached copy of `e816650`;
  existing desktop stack backed up by hash. On the first unchanged Release run,
  two foreground tests failed. The busy-target focus case passed its isolated
  retry; the keyboard-allocation fixture again missed a receiver barrier before
  the allocation assertion. The next integrated run passed both without changing
  the hook or muting the assertions. Keep those observations separate from
  performance data. On a private pipe, two equal samples with two bars produced
  four history entries before the fix. After group-level publication they produce
  two, and detaching the original display does not strand the remaining view.
- **Transport.** The [.NET 11 serializer source](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/JsonSerializer.Read.String.cs)
  confirms the UTF-16 overload transcodes back to bytes. Parse directly while
  owning the frame, release temporary storage before user handlers, and keep
  the client and server's distinct limits/line endings. Characterization tests
  passed on the old reader first: >1 MiB replies on both paths, UTF-8/16/32 BOM
  fallback, CR-only reply delimiters and replacement decoding. Both target
  frameworks passed after the change. Two reversed-order pairs of 20,000
  validated native exchanges isolated reader-only allocation: ~35,403 -> 18,353
  B/op plain and 87,089 -> 33,917-33,920 escaped. Three further pairs isolating
  direct reads before subscription saved another ~260-275 B/op; short-request
  CPU was mixed. Keep this as an allocation improvement, not a CPU guarantee.
- **Palette and pixels.** A separate native Dalil with an isolated state directory
  and fake daemon could not execute the newly displayed selection within two
  seconds when its icon reply was deliberately held. The same test with the new
  host selects the correct window while the icon is still held. Only visible rows
  now request icons, using their own cancellable batch. Review caught two extra
  opportunities: downsample large icons once at the actual display size and keep
  refresh scheduling on the UI thread. A 100-draw small scaling control changed
  from 3,200/4,000 transient bytes to zero (resized/same-size), with the same
  area-average and exact-copy pixels. The two catalogue lists have independent
  membership and order but share the same joined objects on their overlap.
  The opaque renderer now flushes GDI **before** overwriting the scratch bitmap;
  this is the synchronization required by [CreateDIBSection](https://learn.microsoft.com/windows/win32/api/wingdi/nf-wingdi-createdibsection).
- **Idle, watcher and config.** Use the existing message/post wake when Dalil is
  closed. Only an open palette needs its 250 ms stranded-window watchdog. Ayn
  batches simultaneously ready source handles, re-arms notifications before
  reading, and makes a full reading on startup/reload. A counting store verifies
  no registry walks for audio or power, and one device read for its own change.
  Check-config and doctor now share one parse among all section validators;
  daemon diagnostics use the characters actually parsed.

## Combined equal-work comparison

Four reversed-order native pairs against the .NET 11 source baseline. Same
request/reply content and validation on both sides; the figures include both
ends of the private pipe. Means are per exchange. Escaped sizes are input
characters, not encoded frame lengths.

| Work | Before B/op | After B/op | CPU ms/op before → after | Elapsed reduction |
|---|---:|---:|---:|---:|
| 64 ASCII characters | 2,712 | 1,937 | 0.0330 → 0.0313 | 3.1% |
| 4,096 ASCII | 35,409 | 18,081 | 0.0884 → 0.0627 | 33.1% |
| 4,096 escaped/Unicode | 87,087 | 33,666 | 0.3213 → 0.1877 | 42.8% |
| 32,768 escaped/Unicode | 1,300,795 | 877,070 | 2.3958 → 1.2904 | 46.7% |

Gen0 collections per 25,000 escaped 4K exchanges averaged 127.75 → 60;
rare Gen1/2 collections still occurred, and one small-payload pair used more
CPU. The 32K runs used 3,000 exchanges per case. Layout and inverse resize
retained zero warmed B/op and identical geometry checksums for 200,000
operations; timing ranges overlap. The five x64 native programs together grew
by 129,536 bytes; the saving is in work and allocation, not download size.

All 3,968 Release test cases passed with coverage, including both IPC TFMs, the
real palette, foreground and real-daemon tests. Both Windows architectures
published; the ARM64 binaries were cross-built, not executed on this x64 PC.
The IPC package contains both documented library assets. All 39 documentation
snippets and 30 example checks passed.

For reproduction, `tools/measure-performance.ps1 -Kinds ipc` accepts the two
published probes, payload size, operation count and `-Escaped`. The palette
regression (`ColdPaletteTests.FreshRowCanBeChosenWhileItsFirstIconReplyIsStillHeld`)
normally launches the Release apphost but accepts `SHUBBAK_TEST_DALIL_BINARY`
for comparing published binaries under the identical controlled server. It
posts Enter only to its own palette, and requires the resulting command (the
selected handle), not just an HWND taking the foreground. `measure-queries.ps1`
now accepts `-Kinds palette-all` explicitly; the original harness mapped that
name to `palette`, which would not exercise the second desktop traversal.

## Native desktop checks and final review

- **Expanded catalogue:** four reversed pairs, 600 queries per case, same native
  client for both daemons. `palette-all` median fell from 1.039–1.077 to
  0.692–0.707 ms, p99 from 2.422–2.571 to 1.729–1.944 ms. Daemon CPU averaged
  566 → 352 ms per 600. Ordinary `palette` timings overlapped; its daemon CPU
  was higher in the short series. A four-pair, 4,000-query follow-up had three
  lower and one higher candidate CPU totals. No general ordinary-query win is
  inferred. The client (the final native probe) is held fixed within each comparison.
- **Cold selection:** the old published palette was visible and held foreground,
  but sent no command while its icon reply was held. One initial candidate run
  also timed out without enough evidence to identify why. Failure diagnostics now
  report visibility, foreground, pipe traffic and the child's log. Twelve subsequent
  native candidate checks passed; the final paired fixture with the normal
  best-effort foreground grant again failed on the old binary and passed on the
  new one. Do not equate complete test duration with paint latency.
- **Input/frames:** the 144 Hz series comprised 44,800 measured application edges
  including stopped controls. Both versions averaged about 6.95 ms between observed
  geometry changes under animation + four saturated clients. Neither had intervals
  over two periods; both had 0 B frame p99/max in these warmed diagnostic samples.
  Geometry p99 was 9.30–10.54 ms before and 9.20–9.41 ms after. Application tails
  were mixed, including a 29.33 ms candidate maximum. The higher initial saturated
  IPC p99.9 warranted a follow-up: 96,000 more edges, four reversed pairs each at
  saturation and 10 ms pacing. Saturated p99 was 2.291–2.372 → 2.258–2.301 ms and
  p99.9 2.780–3.071 → 2.737–2.983 ms. Paced p99 ranges overlapped. These are
  software delivery and applied rectangles, not physical presentation latency.
- **Normal four-resident stack:** identical config and five window handles across
  all four runs (baseline/current/current/baseline); 400 successful palette
  activations, 160 reloads and 112,000 measured input edges, including suspend
  and resume. Combined private memory after 40 reloads: **96.84–102.24 →
  93.73–94.50 MiB**. Palette foreground p99 was mixed (6.07–7.07 → 6.54–7.68 ms).
  No lost, duplicated, reordered or wrong-edge input was reported in these or
  the two input matrices above, **252,800 measured edges** total excluding warmup.
- **Idle memory:** the normal 60-second series had 46.20–46.33 → 41.29–44.63 MiB
  private; CPU was mixed (62.5–156.25 → 125–203.125 ms). A separate stable-desktop
  120-second ABBA series enforced the same configuration and HWND set throughout:
  private **46.81–49.12 → 41.52–41.67 MiB**, working set **105.20–108.25 →
  100.25–100.41 MiB**, CPU 234.375–406.25 → 93.75–203.125 ms. CPU counters move
  in 15.625 ms steps. The longer series favors the candidate; the two series
  together do not establish that every idle session consumes less CPU.
- **Controller correction:** the first resident comparison could not replace an
  executable directly after `stop` reported the instance mutex released; it
  produced no accepted measurements. The two replacement-based controllers now
  wait for their own resident process handles to signal and allow a bounded retry
  for Windows image-sharing errors. The later resource series completed normally.
- **Delivery:** verified PE machine types and absence of managed metadata for
  all ten native programs, and both IPC assemblies/XMLs against their packaged
  hashes. Native check-config output and exit codes were identical for the
  example, warnings and syntax-error fixtures. The five binaries in `dist` match
  the measured x64 set. The normal session is running; original local binaries
  are retained under `artifacts/lean-dec04/original-dist/`.
  A competing restore from the query controller and its outer launcher left a
  second, refused launcher alive during verification. The live owner was shut
  down gracefully, the leftover test launch was removed, and the session was
  restarted once. Final smoke verified one WM, one Taj, one Dalil and one Ayn,
  with no benchmark helper, dropped keys or hook faults.

Remaining cost: large escaped v2 payloads still allocate for their string-valued
bodies and spill beyond the bounded temporary pool. A future pass should start
with the actual frequency and sizes of such messages before adding retained
buffers or a versioned transport. These data do not justify a global GC, hook
or animation-clock change.
