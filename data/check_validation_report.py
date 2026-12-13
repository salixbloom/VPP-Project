"""Exercise demand validation alignment, peak timing and pass/fail reporting."""

import json
from datetime import UTC, datetime
from pathlib import Path
import tempfile
import unittest
from xml.etree import ElementTree

from eia930 import OUTPUT_COLUMNS, WINDOWS
from spokane import write_csv
from validation_report import HOUR, SIMULATION_COLUMNS, normalized, peak_errors, read_hours, report


def hours(start, count):
    return [(start + index * HOUR).strftime("%Y-%m-%dT%H:%M:%SZ") for index in range(count)]


class ValidationReportTests(unittest.TestCase):
    def test_normalization_removes_positive_scale(self):
        self.assertEqual(normalized([1, 3]), normalized([2000, 6000]))

    def test_peak_timing_wraps_local_clock_and_prefers_earliest_tie(self):
        window = WINDOWS[0]
        start = window.start.astimezone(UTC)
        instants = [start + index * HOUR for index in range(24)]
        actual, simulated = [1] * 24, [1] * 24
        actual[22] = actual[23] = simulated[0] = simulated[1] = 2
        [(day, expected, observed, error)] = peak_errors(instants, simulated, actual, window.start.tzinfo)
        self.assertEqual((day, expected, observed, error), (window.start.date(), 0, 22, 2))

    def test_rejects_missing_last_hour_and_bad_rows(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "test.csv"
            start = datetime(2021, 6, 1, tzinfo=UTC)
            clock = hours(start, 3)
            good = [(time, 10, 1) for time in clock]
            cases = (
                (good[:2], "exactly"),
                ([good[0], good[0], good[2]], "unexpected row"),
                ([good[0], good[2], good[1]], "unexpected row"),
                (good + [(clock[-1], 10, 1)], "unexpected row"),
                ([*good[:2], (clock[-1], "nan", 1)], "invalid value"),
                ([*good[:2], (clock[-1], 1, -1)], "invalid household import"),
                ([*good[:2], (clock[-1], 1, None)], "invalid household import"),
            )
            for rows, message in cases:
                with self.subTest(rows=rows):
                    write_csv(path, SIMULATION_COLUMNS, rows)
                    with self.assertRaisesRegex(ValueError, message):
                        list(read_hours(path, SIMULATION_COLUMNS, start, 3))

    def test_failing_comparisons_still_publish_plots_and_data(self):
        for aligned in (True, False):
            with self.subTest(aligned=aligned), tempfile.TemporaryDirectory() as folder:
                root = Path(folder)
                for window in WINDOWS:
                    label = window.start.strftime("%Y-%m")
                    start = window.start.astimezone(UTC)
                    clock = hours(start, (window.end.astimezone(UTC) - start) // HOUR)
                    actual = [2500 + 10 * (index % 24) for index in range(len(clock))]
                    simulated = [value * 0.1 if aligned else 100 - index % 24
                                 for index, value in enumerate(actual)]
                    write_csv(root / f"ava-{label}.csv", OUTPUT_COLUMNS,
                              ((hour, value, value, None) for hour, value in zip(clock, actual)))
                    write_csv(root / f"{label}.csv", SIMULATION_COLUMNS,
                              ((hour, value, 1) for hour, value in zip(clock, simulated)))
                annual = hours(datetime(2021, 1, 1, tzinfo=UTC), 8760)
                write_csv(root / "annual-2021.csv", SIMULATION_COLUMNS, ((hour, 200, 1.2) for hour in annual))

                self.assertEqual(report(root, root, root / "report"), aligned)
                metrics = json.loads((root / "report" / "metrics.json").read_text())
                self.assertEqual(metrics["periods"]["2024-01"]["shape_passed"], aligned)
                self.assertAlmostEqual(metrics["annual"]["kwh_per_home"], 10512)
                self.assertEqual(metrics["periods"]["2021-06"]["hours"], 720)
                for name in ("index.html", "2021-06.svg", "2024-01.svg", "hourly-2024-01.csv",
                             "peaks-2021-06.csv"):
                    self.assertGreater((root / "report" / name).stat().st_size, 0)
                for period in ("2021-06", "2024-01"):
                    plot = ElementTree.parse(root / "report" / f"{period}.svg")
                    self.assertEqual(len(plot.findall("{http://www.w3.org/2000/svg}polyline")), 2)


if __name__ == "__main__":
    unittest.main()
