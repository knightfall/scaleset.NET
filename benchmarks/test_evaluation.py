"""Fast checks for the evaluation itself. No .NET runtime or network required."""

import csv
import io
import tempfile
import unittest
from pathlib import Path

import run
import summarize


def records(rows):
    return list(csv.DictReader(io.StringIO(summarize.csv_text(rows))))


class EvaluationTests(unittest.TestCase):
    def test_get_and_delete_are_added_within_each_round_before_taking_medians(self):
        samples = {
            ("client", "GET 200 1 jobs 242 bytes", "", "B"): [1, 1, 1, 101, 10, 10, 10, 10],
            ("client", "DELETE 204", "", "B"): [101, 1, 1, 1, 3, 3, 3, 3],
        }
        rows = records(summarize.comparison(samples))
        combined, = [row for row in rows if row["scenario"] == "GET one job plus DELETE"]
        self.assertEqual(float(combined["main"]), 52)
        self.assertEqual(float(combined["optimized"]), 13)
        self.assertEqual(float(combined["reduction_percent"]), 75)

    def test_pairs_use_the_median_of_changes_and_count_ties_separately(self):
        pairs = [
            {"main_us": a, "optimized_us": b, "main_B": 1, "optimized_B": 1}
            for a, b in [(2, 1), (4, 4), (100, 10)]
        ]
        row, = records(summarize.paired_summary({("test", 1, 1, 1): pairs}))
        self.assertEqual(float(row["median_paired_time_reduction_percent"]), 50)
        self.assertEqual(int(row["faster"]), 2)

    def test_rejects_a_duplicate_pair_even_if_row_count_matches(self):
        with (summarize.DATA / "pairs.csv").open(encoding="utf-8") as file:
            rows = list(csv.reader(file))
        rows[-1] = rows[-2]
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "pairs.csv"
            path.write_text(summarize.csv_text(rows), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "duplicate pairs"):
                summarize.read_pairs(path)

    def test_rejects_missing_and_invalid_process_observations(self):
        with (summarize.DATA / "process-medians.csv").open(encoding="utf-8") as file:
            header, row, *_ = csv.reader(file)
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "medians.csv"
            for ending in ([], [""], ["nan"], ["inf"], ["-1"]):
                with self.subTest(ending=ending):
                    path.write_text(summarize.csv_text([header, row[:-1] + ending]), encoding="utf-8")
                    with self.assertRaises(ValueError):
                        summarize.read_samples(path)

    def test_rejects_changed_capacity_digest_and_missing_parser_results(self):
        reports = {}
        for line in (summarize.DATA / "verification.txt").read_text(encoding="utf-8").splitlines():
            if line.startswith("["):
                section = line[1:-1]
                reports[section] = ""
            else:
                reports[section] += line + "\n"
        run.validate_checks(reports, True)
        for key, value in [
            ("optimized/verify", reports["optimized/verify"].replace("SHA256 ", "SHA256 0")),
            ("main/reader", ""),
            ("parser", ""),
        ]:
            with self.subTest(key=key), self.assertRaises(ValueError):
                run.validate_checks({**reports, key: value}, True)
