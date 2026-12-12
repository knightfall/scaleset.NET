"""Run the shared runtime evaluation against two committed revisions."""

import argparse
import csv
import filecmp
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path

import summarize

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
BASE = "7a062e852fc8f84f5ca90c24962518212cfa29f1"
CANDIDATE = "22e6a2ce2621e3b3832cfbe5a22a74af6412cf38"
# Executable and the project whose Release assembly it must reference.
PROBES = {
    "client": ("ScaleSet.Client.Tests", "ScaleSet.Client"),
    "hosting": ("Probes", "ScaleSet.Hosting"),
    "listener": ("ListenerProbe", "ScaleSet.Listener"),
    "startup": ("StartupProbe", "ScaleSet.Autoscaler"),
    "telemetry": ("TelemetryProbe", "ScaleSet.Autoscaler"),
    "verify": ("Verification", "ScaleSet.Autoscaler"),
    "parser": ("ParserPair", None),  # Loads both client assemblies at runtime.
}


def resolve(ref):
    result = subprocess.run(
        ["git", "rev-parse", "--quiet", "--verify", "--end-of-options", f"{ref}^{{commit}}"],
        cwd=REPO, capture_output=True, text=True,
    )
    if result.returncode:
        raise ValueError(f"Missing commit {ref!r}. Fetch its history or specify a local revision.")
    return result.stdout.strip()


def build_tree(root, sha):
    # No checkout, no local edits, no pre-existing binaries.
    archive = root.with_suffix(".zip")
    subprocess.run(["git", "archive", "--format=zip", f"--output={archive}", sha], cwd=REPO, check=True)
    with zipfile.ZipFile(archive) as tree:
        tree.extractall(root)
    subprocess.run(["dotnet", "restore", "ScaleSet.slnx", "--locked-mode", "-v:q"], cwd=root, check=True)
    subprocess.run(["dotnet", "build", "ScaleSet.slnx", "-c", "Release", "--no-restore",
                    "-p:RunAnalyzersDuringBuild=true", "-v:q"], cwd=root, check=True)
    return subprocess.check_output(["dotnet", "--version"], cwd=root, text=True).strip()


def build_probe(work, folder, root):
    # Build the same probe source separately for each version. Do not inherit
    # either revision's solution-level output paths or overwrite its test DLLs.
    directory = work / folder
    directory.mkdir(parents=True)
    for source in (HERE / folder).iterdir():
        if source.suffix in (".cs", ".csproj"):
            shutil.copyfile(source, directory / source.name)
    subprocess.run(["dotnet", "build", "-c", "Release", "-m:1", "-v:q",
                    f"-p:ScaleSetRoot={root}", "-p:BuildProjectReferences=false",
                    "-p:UseSharedCompilation=false", "--no-incremental"], cwd=directory, check=True)
    executable, target = PROBES[folder]
    output = directory / "bin/Release/net10.0"
    if target:
        for project in ("ScaleSet.Client", "ScaleSet.Hosting", "ScaleSet.Listener", "ScaleSet.Autoscaler"):
            copy = output / f"{project}.dll"
            original = root / "artifacts/bin" / project / "release" / copy.name
            if project == target or copy.exists():
                if not filecmp.cmp(copy, original, shallow=False):
                    raise ValueError(f"{folder} loaded an unexpected {project} assembly")
    return output / f"{executable}.dll"


def execute(program, *args):
    return subprocess.check_output(
        ["dotnet", program, *args], cwd=program.parent, text=True, encoding="utf-8",
        env={**os.environ, "DOTNET_TieredCompilation": "0"},
    )


def validate_checks(reports, recorded_revisions):
    # These counters and the transcript digest must match across builds.
    # A version string or an EXPLAIN plan can legitimately differ.
    for label in ("Journal matched ", "Configuration matched ", "Capacity transcript "):
        matches = []
        for version in summarize.VERSIONS:
            lines = reports[f"{version}/verify"].splitlines()
            matches.append([line for line in lines if line.startswith(label)])
        if len(matches[0]) != 1 or matches[0] != matches[1]:
            raise ValueError(f"Missing or different results for {label.strip()}")
    reader = reports["main/reader"]
    if len(reader.splitlines()) != 2 or reader != reports["optimized/reader"]:
        raise ValueError("Response reader checks differ or are incomplete")
    if not reports["parser"].startswith("Public parser matched 2080 comparisons "):
        raise ValueError("Parser comparison did not finish")
    if recorded_revisions and "SEARCH operations " not in reports["optimized/verify"]:
        raise ValueError("The recorded candidate did not report its SQLite index lookup")


def outcomes(text):
    return [line for line in text.splitlines()
            if not line.startswith(("Runtime ", "SQLite ", "SEARCH operations "))]


def verify(roots, probes, output, recorded_revisions):
    reports = {}
    for version in summarize.VERSIONS:
        reports[f"{version}/reader"] = execute(probes[version, "client"], "--check")
        reports[f"{version}/verify"] = execute(probes[version, "verify"])
    reports["parser"] = execute(probes["parser"], *roots.values(), "--verify")

    # Group both versions of a check together as in the archived transcript.
    sections = ("main/verify", "optimized/verify", "main/reader", "optimized/reader", "parser")
    log = "".join(f"[{key}]\n{reports[key]}" for key in sections)
    (output / "verification.txt").write_text(log, encoding="utf-8")
    print(log, end="")
    validate_checks(reports, recorded_revisions)
    reference = (summarize.DATA / "verification.txt").read_text(encoding="utf-8")
    if log != reference:
        print("Verification output differs from the recorded run. Check verification.txt.", file=sys.stderr)
        if recorded_revisions and outcomes(log) != outcomes(reference):
            raise ValueError("Behaviour differs from the original evaluation")
    return log == reference


def measure(roots, probes, output):
    raw = output / "raw"
    raw.mkdir()
    for n in summarize.ROUNDS:
        order = summarize.VERSIONS if n % 2 else summarize.VERSIONS[::-1]
        for name in summarize.WORKLOADS:
            print(f"Round {n} — {name} ({', '.join(order)})", flush=True)
            for version in order:
                result = execute(probes[version, name])
                (raw / f"{version}-{name}-{n}.txt").write_text(result, encoding="utf-8")

    # The GET adapter is compiled once against the baseline and instantiated
    # inside each client's load context. PollFixture checks the loaded DLL path.
    for name, adapter in [("parser", []), ("poll", [probes["main", "client"]])]:
        for n in summarize.ROUNDS:
            print(f"Paired {name} round {n}", flush=True)
            result = execute(probes["parser"], *roots.values(), str(n), *adapter)
            (raw / f"{name}-{n}.csv").write_text(result, encoding="utf-8")
    summarize.collect(raw, output)
    summarize.summarize(output)


def run(options):
    commits = {"main": resolve(options.base), "optimized": resolve(options.candidate)}
    if commits["main"] == commits["optimized"]:
        raise ValueError("Select two different commits")
    inputs = summarize.check_inputs()
    if options.output:
        output = options.output.resolve()
        output.mkdir(parents=True, exist_ok=False)
    else:
        parent = REPO / "artifacts/benchmarks"
        parent.mkdir(parents=True, exist_ok=True)
        output = Path(tempfile.mkdtemp(dir=parent, prefix=options.command + "-"))
    print(f"Results in {output}", flush=True)
    roots = {}
    probes = {}
    metadata = {
        "command": options.command,
        "commits": commits,
        "started_utc": datetime.now(timezone.utc).isoformat(),
        "platform": platform.platform(),
        "python": platform.python_version(),
        "DOTNET_TieredCompilation": "0",
        "files": {**inputs, **summarize.hashes("run.py", "summarize.py")},
    }
    with tempfile.TemporaryDirectory(prefix="scaleset-eval-") as temp:
        work = Path(temp)
        if shutil.which("findmnt"):
            filesystem = subprocess.run(
                ["findmnt", "-n", "-o", "FSTYPE", "--target", work], capture_output=True, text=True
            )
            if filesystem.returncode == 0:
                metadata["temporary_filesystem"] = filesystem.stdout.strip()
        for version, sha in commits.items():
            print(f"Building {version} {sha}", flush=True)
            roots[version] = work / version
            sdk = build_tree(roots[version], sha)
            if sdk != metadata.setdefault("sdk", sdk):
                raise ValueError("The two revisions selected different .NET SDKs")

        # Select the same SDK and package source as the project for the probes.
        for name in ("global.json", "NuGet.Config"):
            shutil.copyfile(roots["main"] / name, work / name)
        choices = summarize.WORKLOADS if options.command == "compare" else ("client",)
        for folder in (*choices, "verify"):
            for version, root in roots.items():
                probes[version, folder] = build_probe(work / "probes" / version, folder, root)
        probes["parser"] = build_probe(work / "probes", "parser", roots["main"])

        recorded_revisions = commits == {"main": BASE, "optimized": CANDIDATE}
        metadata["matches_recorded_log"] = verify(roots, probes, output, recorded_revisions)
        if options.command == "compare":
            measure(roots, probes, output)

    # Only a completed run gets a manifest. Raw observations survive failures.
    metadata["completed_utc"] = datetime.now(timezone.utc).isoformat()
    (output / "run.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
    print(f"Completed {options.command} in {output}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("audit", help="Recalculate the published tables without building .NET")
    for name, help_text in [("verify", "Run the cross-build checks"),
                            ("compare", "Verify, then collect all timing and allocation observations")]:
        command = commands.add_parser(name, help=help_text)
        command.add_argument("--base", default=BASE, help=f"Baseline Git revision (default {BASE[:7]})")
        command.add_argument("--candidate", default=CANDIDATE, help=f"Candidate Git revision (default {CANDIDATE[:7]})")
        command.add_argument("--output", type=Path, help="New results directory (default under artifacts/benchmarks)")
    options = parser.parse_args()
    try:
        if options.command == "audit":
            summarize.audit()
        else:
            run(options)
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError, csv.Error) as error:
        print(f"Evaluation failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
