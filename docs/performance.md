# Runtime performance

With 500 active runners, the changes in [PR #91](https://github.com/knightfall/scaleset.NET/pull/91)
cut the time to process 10 job starts and 10 completions from **82.7 ms to
8.07 ms** (90.2%). Managed allocations fell from **26.4 MB to 400 KB** per
batch (98.5%). Both versions committed 20 state changes and made 10 provider
inspections.

These measurements compare [`7a062e8`](https://github.com/knightfall/scaleset.NET/commit/7a062e852fc8f84f5ca90c24962518212cfa29f1)
with [`22e6a2c`](https://github.com/knightfall/scaleset.NET/commit/22e6a2ce2621e3b3832cfbe5a22a74af6412cf38)
on 12 December 2026. They cover local processing with simulated network calls.

The measured revision predates the documentation and the review harness.
The [evaluation guide](../benchmarks/README.md) explains how to check the
recorded data, rebuild both commits and run the same workloads. From the
repository root, `python3 benchmarks/run.py audit` recalculates the tables
without building either revision.

## Why runner lookups got faster

The handler used to load and decode every active SQLite row to identify the
runner for each event. With 500 runners and 20 events, that works out to
10,000 row decodes for identity checks alone, plus 500 for cleanup. These
counts follow from the code and fixture size. The harness times the whole
callback, including the state transitions and provider inspections.

The [activity handler](../src/ScaleSet.Hosting/Controller/ScaleSetMessageHandler.Capacity.cs)
now uses the existing unique runner-name index to decode one row per
matching event. It accepts a match only when the ownership scope, numeric
GitHub runner ID and exact name agree. Misses, conflicting evidence and
custom journals still use a scan.

The [file journal](../src/ScaleSet.Hosting/State/FileRunnerStateJournal.cs)
keeps an immutable snapshot of active runners. When membership is stable, it
applies confirmed local revisions in one pass on the next snapshot read.
Changed membership, an uncertain commit or a change from another connection
triggers a fresh query. The journal checks other connections' commits using
[SQLite `data_version`](https://www.sqlite.org/pragma.html#pragma_data_version).

[Cleanup](../src/ScaleSet.Hosting/Controller/ScaleSetMessageHandler.Cleanup.cs)
uses the snapshot's candidate list and checks live leases on every callback,
even when the queue is empty. This catches leases recorded after a runner
left the active set. During [shutdown](../src/ScaleSet.Hosting/Controller/ScaleSetMessageHandler.Drain.cs)
the controller rechecks durable state after looking up idle runners. The
journal still enforces revision checks. The listener waits for the handler
to finish before acknowledging a delivery.

| Handler workload with 500 runners | Time before | Time after | Allocated before | Allocated after |
| --- | ---: | ---: | ---: | ---: |
| 10 starts and 10 completions | 82.7 ms | 8.07 ms | 26.4 MB | 400 KB |
| Replay 20 starts for already busy runners | 74.0 ms | 1.59 ms | 26.3 MB | 176 KB |
| Empty callback with all runners busy | 3.54 ms | 40.7 µs | 1.32 MB | 3.16 KB |

The snapshot retains memory proportional to the active fleet. Looking up
one runner can also defer detection of a corrupt, unrelated row until an
inventory read.

## Where else work was removed

| Workload | Before | After | What changed |
| --- | ---: | ---: | --- |
| Plan capacity for 500 runners across 50 sets | 141.2 µs | 22.5 µs | Reuse occupancy totals while the ledger version is unchanged. |
| Change one runner's state and plan again | 139.7 µs | 98.9 µs | Rebuild the snapshot once and use its totals for allocation. |
| Build configuration and bind 8 sets | 1.04 ms | 0.72 ms | Index child keys when the product settings load. |
| Build configuration and bind 500 sets | 988.8 ms | 57.7 ms | The same index avoids more repeated scans as the number of keys grows. |
| Receive one job and acknowledge it | 29,698 B | 7,400 B | Pool response buffers, decode nested JSON in UTF-8 and skip the expected HTTP 204 body. |
| Create a checkpoint delivery for 500 unlabelled starts | 88,280 B | 4,208 B | Reuse immutable job records. |
| Create the same delivery with two labels per job | 120,280 B | 120,208 B | Mutable labels still require defensive copies. |
| Redact an unchanged log template with eight known secrets | 520 B | 0 B | Sort secrets longest first when the list changes. |

The [capacity coordinator](../src/ScaleSet.Hosting/Capacity/HostCapacityCoordinator.cs)
reads creation leases independently of the ledger version. The
[configuration provider](../src/ScaleSet.Autoscaler/Configuration/AutoscalerApplicationConfiguration.cs)
falls back to scanning after programmatic edits until the next load.
[Checkpoint creation](../src/ScaleSet.Listener/ListenerDeliverySnapshot.cs)
still validates limits, copies collections and removes acquisition URLs.
The [redaction](../src/ScaleSet.Autoscaler/Telemetry/SecretRedactor.cs)
measurement excludes exporter I/O and messages that need replacements.

## Queue responses and diagnostics

The [queue client](../src/ScaleSet.Client/MessageSessionClient.cs) reuses
the queue address for the lifetime of a token and refreshes both together.
The [HTTP transport](../src/ScaleSet.Client/Transport/ScaleSetClient.Transport.cs)
defers diagnostic redaction until a failure and reuses default retry settings.

The [response reader](../src/ScaleSet.Client/Transport/ScaleSetClientDiagnostics.cs)
collects bytes in pooled blocks, then copies the confirmed bytes once into
an independently owned array. The [parser](../src/ScaleSet.Client/Wire/RunnerScaleSetMessageParser.cs)
unescapes the embedded job array directly into UTF-8 and creates each job
list on first use. Temporary buffers return to the pool with clearing enabled.
The pool can retain them for reuse.

If a successful response **larger than 64 KiB** fails to decode,
[`BodyPreview`](../src/ScaleSet.Client/ScaleSetApiException.cs) is omitted.
The bounded raw snapshot and domain error classification remain available.
Raw snapshots can contain secrets.

### Where elapsed time increased

Three of the 59 separate-process timings had higher medians on the
optimised build. The ranges of process medians overlapped in all three.

| Workload | Before | After | Increase |
| --- | ---: | ---: | ---: |
| Parse one available job (242 bytes) | 4.717 µs | 5.389 µs | 14.25% |
| Parse 20 job starts (3,551 bytes) | 53.395 µs | 54.670 µs | 2.39% |
| GET 1,000 jobs (173,963 bytes) | 3.440 ms | 3.632 ms | 5.57% |

For the 1,000-job GET, allocations fell **47.5%**, from 2.05 MB to 1.08 MB.
Timing depended on the method. In a second test, each of four
processes ran both builds with identical responses and alternating order.
The optimized GET was faster in [44 of 48 paired batches](benchmarks/queue-get-1000.csv).
The median of `100 × (1 − optimized_us / main_us)` across the pairs was
19.15%. The allocation saving was consistent across both comparisons.

## Measurement method

The [119 summary rows](benchmarks/shared-runtime.csv) come
from Linux x64 Release builds using SDK 10.0.404, .NET 10.0.15,
Microsoft.Data.Sqlite 10.0.12 and SQLite 3.53.3. Tiered compilation was
disabled. Each build ran in four fresh processes per workload, alternating
which build ran first. Each process measured seven batches after warmup.
The reported value is the median of the four process medians. The
[saved inputs](../benchmarks/data/process-medians.csv) contain those
process medians. Individual batch timings for these runs were not retained.
The [separate paired experiments](../benchmarks/data/pairs.csv) retain all
336 measured pairs. The [paired summary](benchmarks/paired-summary.csv)
shows all seven workloads, including cases where the two builds were close.

The [journal tests](../tests/ScaleSet.Hosting.Tests/State/FileRunnerStateJournalTests.cs)
cover snapshot refresh and the [parser tests](../tests/ScaleSet.Client.Tests/RunnerScaleSetMessageParserTests.cs)
cover queue decoding. The [cross-build checks](../benchmarks/data/verification.txt)
compared hashes covering 1,800 capacity plans and compared 2,080 parser
outcomes, including 172 matching exceptions. For each build, 80 active
journal reads agreed with full database reads across 455 committed revisions.

### Mixed delivery setup

1. Use a local provider fixture and a fresh journal for one set with 10 starting and
   490 busy runners, each with an active capacity lease and a running resource.
2. Run one empty callback. Time one `HandleAsync` call with starts for the
   first 10 runners and completions for 10 distinct busy runners. Return
   running resources from the provider's inspections.
3. Outside the timed interval, check for 20 revised operations, 490 busy
   runners, 10 completed runners and 10 inspections. Compare the active
   snapshot with a fresh database read. Recreate the fleet for each trial.

### Reading the results

In the CSV, `size` counts scale sets for startup and the `*_500_occupants`
cases, jobs for parsing and checkpoints, secrets for redaction and active
runners for other hosting cases. Client scenarios describe their own sizes.
Positive reductions mean less time (`us`) or fewer allocated bytes (`B`).
Minima and maxima span the four process medians. The tables use decimal KB
and MB. Each row in the separate paired GET file reports time and allocated
bytes per request for a batch of 16 requests per build.

Hosting measurements count process-wide managed allocations to include
async work. Synchronous measurements count allocations on the calling thread.
The one-job allocation figure sums separate GET and DELETE measurements.
The journal used real commits on a memory-backed filesystem. Physical disk
latency, live GitHub traffic, peak retained memory and production tail latency
were outside the measurement.
