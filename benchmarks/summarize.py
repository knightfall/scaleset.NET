"""Use the same aggregation for archived and newly collected observations."""

import csv
import hashlib
import io
import math
from collections import defaultdict
from pathlib import Path
from statistics import median

HERE = Path(__file__).resolve().parent
DATA = HERE / "data"
PUBLISHED = HERE.parent / "docs" / "benchmarks"
VERSIONS = ("main", "optimized")
ROUNDS = range(1, 5)
WORKLOADS = ("hosting", "listener", "client", "telemetry", "startup")
KEY = ["category", "scenario", "size", "unit_per_operation"]
COLUMNS = KEY + [f"{version}_{n}" for version in VERSIONS for n in ROUNDS]
PAIRS = ["process", "case", "size", "bytes", "pair", "iterations", "main_us",
         "optimized_us", "main_B", "optimized_B"]


def csv_text(rows):
    output = io.StringIO()
    csv.writer(output, lineterminator="\n").writerows(rows)
    return output.getvalue()


def number(value):
    if value is None:
        raise ValueError("Missing observation")
    result = float(value)
    if not math.isfinite(result) or result < 0:
        raise ValueError(f"Invalid observation {value!r}")
    return result


def process_rows(category, path):
    """Read the original probe formats without changing the timed programs."""
    lines = path.read_text(encoding="utf-8").splitlines()
    if category in ("hosting", "listener"):
        for row in csv.DictReader(lines):
            if None in row or None in row.values() or int(row["iterations"]) < 1:
                raise ValueError(f"Incomplete observation in {path}")
            yield row["case"], row["size"], row["median_us_per_op"], row["median_allocated_bytes_per_op"]
    elif category == "client":
        for line in lines:
            name, allocated, elapsed = line.split(" | ")
            if not allocated.endswith(" B/op") or not elapsed.endswith(" us/op"):
                raise ValueError(f"Unexpected units in {path}")
            yield name, "", elapsed.removesuffix(" us/op"), allocated.removesuffix(" B/op").replace(",", "")
    else:
        for line in lines:
            name, size, elapsed, allocated = line.split(",")
            if not elapsed.endswith("us") or not allocated.endswith("B"):
                raise ValueError(f"Unexpected units in {path}")
            yield name, size, elapsed.removesuffix("us"), allocated.removesuffix("B")


def collect(raw, output):
    """Keep each build and round separate, including when a process ran second."""
    samples = defaultdict(dict)
    for version in VERSIONS:
        for n in ROUNDS:
            for category in WORKLOADS:
                path = raw / f"{version}-{category}-{n}.txt"
                for scenario, size, elapsed, allocated in process_rows(category, path):
                    for unit, value in (("us", elapsed), ("B", allocated)):
                        values = samples[category, scenario, size, unit]
                        if (version, n) in values:
                            raise ValueError(f"Duplicate {scenario}, size {size} in {path}")
                        values[version, n] = number(value)

    samples_csv = [COLUMNS]
    for key, values in sorted(samples.items()):
        if len(values) != len(VERSIONS) * len(ROUNDS):
            raise ValueError(f"Missing process observation for {key}")
        samples_csv.append([*key, *(values[v, n] for v in VERSIONS for n in ROUNDS)])
    (output / "process-medians.csv").write_text(csv_text(samples_csv), encoding="utf-8")

    pairs = [PAIRS]
    for workload in ("parser", "poll"):
        for n in ROUNDS:
            path = raw / f"{workload}-{n}.csv"
            with path.open(encoding="utf-8", newline="") as file:
                reader = csv.reader(file)
                if next(reader, []) != PAIRS[1:]:
                    raise ValueError(f"Invalid header in {path}")
                pairs.extend([n, *row] for row in reader)
    (output / "pairs.csv").write_text(csv_text(pairs), encoding="utf-8")


def read_samples(path):
    samples = {}
    with path.open(encoding="utf-8", newline="") as file:
        rows = csv.reader(file)
        if next(rows, []) != COLUMNS:
            raise ValueError(f"Invalid header in {path}")
        for row in rows:
            key = tuple(row[:4])
            if len(row) != len(COLUMNS) or key in samples:
                raise ValueError(f"Incomplete or duplicate observation {key} in {path}")
            samples[key] = list(map(number, row[4:]))
    return samples


def comparison(samples):
    # The combined figure is a sum of two separately measured allocations in
    # each round. It has no corresponding end-to-end timing measurement.
    get = samples["client", "GET 200 1 jobs 242 bytes", "", "B"]
    delete = samples["client", "DELETE 204", "", "B"]
    samples = {**samples, ("client", "GET one job plus DELETE", "", "B"): [a + b for a, b in zip(get, delete)]}
    yield KEY + ["main", "optimized", "reduction_percent", "main_min", "main_max", "optimized_min", "optimized_max"]
    for key, values in sorted(samples.items()):
        before, after = values[:len(ROUNDS)], values[len(ROUNDS):]
        a, b = median(before), median(after)
        reduction = round(100 * (1 - b / a), 2) if a else ""
        yield [*key, round(a, 3), round(b, 3), reduction, min(before), max(before), min(after), max(after)]


def read_pairs(path):
    cases = defaultdict(list)
    with path.open(encoding="utf-8", newline="") as file:
        rows = csv.DictReader(file)
        if rows.fieldnames != PAIRS:
            raise ValueError(f"Invalid header in {path}")
        for row in rows:
            key = (row["case"], row["size"], row["bytes"], row["iterations"])
            if None in row or None in row.values():
                raise ValueError(f"Incomplete pair for {key}")
            if not all(number(row[k]) > 0 for k in ("main_us", "optimized_us")):
                raise ValueError(f"Invalid timings for {key}")
            number(row["main_B"])
            number(row["optimized_B"])
            cases[key].append(row)
    expected = {(n, i) for n in ROUNDS for i in range(12)}
    for key, group in cases.items():
        observed = {(int(row["process"]), int(row["pair"])) for row in group}
        if len(group) != len(expected) or observed != expected:
            raise ValueError(f"Missing or duplicate pairs for {key} in {path}")
    return cases


def paired_summary(cases):
    yield ["case", "size", "bytes", "iterations", "pairs", "faster", "main_us", "optimized_us",
           "median_paired_time_reduction_percent", "main_B", "optimized_B"]
    for key, rows in sorted(cases.items()):
        def middle(column):
            return round(median(float(row[column]) for row in rows), 3)

        changes = [100 * (1 - float(row["optimized_us"]) / float(row["main_us"])) for row in rows]
        yield [*key, len(rows), sum(change > 0 for change in changes), middle("main_us"),
               middle("optimized_us"), round(median(changes), 2), middle("main_B"), middle("optimized_B")]


def summarize(directory, *, audit=False):
    samples = read_samples(directory / "process-medians.csv")
    cases = read_pairs(directory / "pairs.csv")
    if not audit:
        # A missing workload on both sides must also fail, even when the two
        # builds happen to produce matching sets of incomplete observations.
        if samples.keys() != read_samples(DATA / "process-medians.csv").keys():
            raise ValueError("Workload names or sizes differ from the recorded evaluation")
        if cases.keys() != read_pairs(DATA / "pairs.csv").keys():
            raise ValueError("Paired inputs or batch sizes differ from the recorded evaluation")

    large = cases["GET", "1000", "173963", "16"]
    comparisons = list(comparison(samples))
    summaries = {
        "shared-runtime.csv": csv_text(comparisons),
        "queue-get-1000.csv": csv_text([PAIRS, *([row[k] for k in PAIRS] for row in large)]),
        "paired-summary.csv": csv_text(paired_summary(cases)),
    }
    for name, generated in summaries.items():
        if not audit:
            (directory / name).write_text(generated, encoding="utf-8")
        elif generated != (PUBLISHED / name).read_text(encoding="utf-8"):
            raise ValueError(f"Recorded observations do not reproduce {name}")
    if audit:
        print(f"Matched {len(comparisons) - 1} summary rows, {len(cases)} paired summaries "
              f"and {len(large)} large GET pairs.")
    for unit in ("us", "B"):
        rows = [row for row in comparisons[1:] if row[3] == unit]
        lower = sum(row[5] < row[4] for row in rows)
        higher = sum(row[5] > row[4] for row in rows)
        print(f"Separate processes ({unit}): {lower} lower, {higher} higher, {len(rows) - lower - higher} equal.")
    print("Paired results")
    print(summaries["paired-summary.csv"], end="")


def hashes(*patterns):
    return {
        path.relative_to(HERE).as_posix(): hashlib.sha256(path.read_bytes()).hexdigest()
        for pattern in patterns for path in sorted(HERE.glob(pattern))
    }


def check_inputs():
    # A checksum detects accidental changes. It cannot authenticate origin.
    lines = (DATA / "SHA256SUMS").read_text(encoding="utf-8").splitlines()
    expected = {name: digest for digest, name in (line.split("  ", 1) for line in lines)}
    actual = hashes("*/*.cs", "*/*.csproj", "data/*.csv", "data/verification.txt")
    for name in sorted(actual.keys() | expected.keys()):
        if actual.get(name) != expected.get(name):
            raise ValueError(f"Recorded input changed or missing: {name}")
    return actual


def audit():
    check_inputs()
    summarize(DATA, audit=True)
