# Shared runtime evaluation

This evaluation accompanies the [runtime performance report](../docs/performance.md).
It measures local work in the autoscaler, hosting layer, listener and HTTP client.
It uses a real SQLite journal, synthetic queue messages and local provider and
HTTP fixtures. No GitHub token, runner, Docker daemon or live service is needed.

## Reproduce the evaluation

From the repository root, choose the check you need. The commands are independent.

| Command | What it checks |
| --- | --- |
| `python3 benchmarks/run.py audit` | Check input hashes and reproduce the 119 separate-process results, seven paired summaries and 48 large GET pairs. No Git history, network or .NET installation needed. |
| `python3 benchmarks/run.py verify` | Build both revisions and compare behaviour without running the timing trials. |
| `python3 benchmarks/run.py compare` | Run verification first, then repeat all separate-process and paired workloads. |

Use Python 3.9 or newer with its standard library. The two build commands
also need Git, the .NET 10 SDK selected by [global.json](../global.json),
access to the locked NuGet dependencies and enough temporary storage for
two Release builds. The recorded environment was Linux x64 with SDK 10.0.404,
runtime 10.0.15, Microsoft.Data.Sqlite 10.0.12 and SQLite 3.53.3. SQLite
wrote to a memory-backed temporary filesystem. Filesystem latency, CPU
load, runtime patches and scheduling can all affect a repeat run.

### Source revisions

The defaults are the commits used for the recorded measurements.

| CSV label | Default revision | Meaning |
| --- | --- | --- |
| `main` | [`7a062e8`](https://github.com/knightfall/scaleset.NET/commit/7a062e852fc8f84f5ca90c24962518212cfa29f1) | Baseline immediately before the optimisations |
| `optimized` | [`22e6a2c`](https://github.com/knightfall/scaleset.NET/commit/22e6a2ce2621e3b3832cfbe5a22a74af6412cf38) | Measured candidate, before the performance note and this harness |

The labels identify the two inputs regardless of which one ran faster.
The [documentation commit](https://github.com/knightfall/scaleset.NET/compare/22e6a2ce2621e3b3832cfbe5a22a74af6412cf38...43eda6938cedd58be0eb77be64d1eb9d1cc67beb)
changed only the README, report and CSVs. Keep the original revisions when
checking the published results. To evaluate the current committed branch
instead, run `python3 benchmarks/run.py verify --candidate HEAD` or use
`compare --candidate HEAD`. Both commands also accept `--base REF`.

Only run revisions you trust. The runner resolves local commits, exports each
with `git archive` and builds it in a fresh directory. It does not switch
branches or include uncommitted product edits. The harness comes from the
checkout where you invoke it. If a revision is missing, fetch the history
of [PR #91](https://github.com/knightfall/scaleset.NET/pull/91) and its base.
For a full clone with this repository as `origin`, use
`git fetch origin refs/pull/91/head`. A shallow clone may also need
`git fetch --unshallow origin`. The runner never substitutes a different revision.

### Outputs and failure conditions

The [runner](run.py) prints a new directory under `artifacts/benchmarks/`.
Use `--output PATH` with `verify` or `compare` to choose a new directory.
Existing results are never overwritten. Only a completed evaluation gets a
`run.json` with the resolved commits, source hashes, SDK, platform, timestamps
and whether the verification log matches the original exactly.

- `verification.txt` records the real checks on each build. Different runtime
  versions or query plan descriptions can change its text. For the original
  revisions a change to a recorded behavioural result fails the run.
- `compare` also saves process output under `raw/`, normalised observations in
  `process-medians.csv` and `pairs.csv`, and calculated results in
  `shared-runtime.csv`, `paired-summary.csv` and `queue-get-1000.csv`.
- A build failure, unexpected assembly, failed probe, cross-build mismatch
  or incomplete set of measurements exits nonzero. **A slower candidate is
  a valid result.** There is no timing threshold or pass score for speed.

## What the checks establish

| Probe | Evidence and limits |
| --- | --- |
| [Journal and configuration](verify/Program.cs) | On each build, compare 80 active snapshots with fresh database reads across 455 committed revisions. Check 1,656 child-key queries against the framework and verify environment reload. The measured candidate also checks SQLite's query plan after migration. |
| [Capacity planning](verify/Program.cs) | Compare SHA-256 digests of 1,800 seeded plans, ledger snapshots and selected operation outcomes. Agreement shows the builds behaved alike for those inputs. A defect shared by both builds could still pass. |
| [HTTP reader](client/ResponseChecks.cs) | Check bytes, truncation and completion at 32 MiB minus one, exactly 32 MiB and one byte over. Exercise 256 fragmented reads in groups of 16 with varying length hints. |
| [Parser](parser/ParserChecks.cs) | Compare serialised results or exact exception types and messages for both public entry points. The original 2,080 comparisons included 1,908 successful parses and 172 matching exceptions. |

The five standalone timing programs exercise [hosting](hosting/Program.cs),
[HTTP](client/Program.cs), [checkpoints](listener/Program.cs),
[configuration](startup/Program.cs) and [redaction](telemetry/Program.cs).
The [client probe](client/Probe.csproj) uses the existing friend assembly
name to call the internal reader and session. The runner builds it outside
the solution and checks the referenced Release binaries. The paired
[parser](parser/Program.cs) and [GET](parser/PollChecks.cs) tests load
both client builds into distinct assembly load contexts. The
[GET fixture](client/PollFixture.cs) checks the loaded client path.

## Recorded inputs and calculations

The [original verification output](data/verification.txt) and data below
come from the final comparison on 12 December 2026. The seven project files
and their C# sources match the archived probes, apart from one trailing blank
line removed from `startup/Program.cs`. The Python runner and
[aggregation code](summarize.py) were added afterwards. The
[SHA-256 checksums](data/SHA256SUMS) detect local changes to recorded inputs
and workloads. They cannot independently establish how the observations
were collected.

- [Process medians](data/process-medians.csv) contain 59 workloads × two
  metrics × two builds × four rounds. The baseline ran first in odd rounds.
  Each process reported medians from seven batches after warmup, rounded by
  the probe. The individual batch values were not saved. Each summary
  takes the median and range of the four reported medians. The 119th
  metric adds the separately measured one-job GET and DELETE allocations
  within each round before taking the median.
- [Paired observations](data/pairs.csv) include all five parser inputs
  and both complete GET inputs. Each of four processes ran two warmup
  pairs and 12 measured pairs per input, alternating order. Each row
  reports microseconds and managed bytes per operation. In the
  [paired summary](../docs/benchmarks/paired-summary.csv), `faster` counts
  pairs where the candidate took less time. Ties do not count. The paired
  percentage is the median of the 48 individual
  `100 × (1 − optimized_us / main_us)` values. It can differ from the
  percentage calculated from the two medians.
- The probes disable tiered compilation for measurements. Hosting counts
  process-wide managed allocations to include asynchronous work. Other
  probes count allocations on the calling thread. Allocation counts
  exclude retained heap size and native memory. These trials cannot
  establish production tail latency, live provider throughput or the
  effect of physical disk writes.

Run `python3 -m unittest discover -s benchmarks` to test the aggregation
and failure checks with the Python standard library.
