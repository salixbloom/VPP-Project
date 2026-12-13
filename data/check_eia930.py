import csv
from datetime import UTC, datetime, timezone
from io import StringIO
import unittest

from eia930 import COLUMNS, DemandHour, HOUR, format_hour, read_demand


class Eia930Tests(unittest.TestCase):
    def setUp(self):
        local = timezone(-7 * HOUR)
        self.start = datetime(2021, 6, 30, 22, tzinfo=local)
        self.end = datetime(2021, 7, 1, tzinfo=local)
        self.penultimate = (
            "AVA", "06/30/2021", "06/30/2021 11:00:00 PM", "07/01/2021 6:00:00 AM",
            "2,000", "", "2,000",
        )
        self.last = (
            "AVA", "06/30/2021", "07/01/2021 12:00:00 AM", "07/01/2021 7:00:00 AM",
            "-58000", "1,700", "1,700",
        )

    def extract(self, *samples, header=COLUMNS):
        data = StringIO(newline="")
        csv.writer(data).writerows([header, *samples])
        data.seek(0)
        return list(read_demand(data, self.start, self.end))

    def test_emits_utc_hour_starts_and_keeps_the_eia_imputation(self):
        other = ("BPAT", *self.last[1:-1], "irrelevant")
        # The final June operating hour ends at midnight with a July UTC date.
        result = self.extract(self.last, other, self.penultimate)
        self.assertEqual(result, [
            DemandHour(datetime(2021, 7, 1, 5, tzinfo=UTC), 2_000_000, 2_000_000, None),
            DemandHour(datetime(2021, 7, 1, 6, tzinfo=UTC), 1_700_000, -58_000_000, 1_700_000),
        ])
        self.assertEqual(format_hour(result[-1]),
                         ("2021-07-01T06:00:00Z", 1_700_000, -58_000_000, 1_700_000))

    def test_requires_each_hour_once(self):
        with self.assertRaisesRegex(ValueError, "missing AVA hour"):
            self.extract(self.penultimate)
        with self.assertRaisesRegex(ValueError, "duplicate AVA hour"):
            self.extract(self.penultimate, self.last, self.last)

    def test_rejects_an_unsynchronized_local_hour_label(self):
        wrong_local = (*self.last[:2], "06/30/2021 10:00:00 PM", *self.last[3:])
        with self.assertRaisesRegex(ValueError, "inconsistent AVA timestamp"):
            self.extract(self.penultimate, wrong_local)

    def test_fails_if_adjusted_demand_is_unavailable(self):
        for value in ("", "-1", "junk"):
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, "invalid .*demand"):
                self.extract(self.penultimate, (*self.last[:-1], value))

    def test_requires_the_adjusted_demand_column(self):
        with self.assertRaisesRegex(ValueError, "missing required"):
            self.extract(header=COLUMNS[:-1])


if __name__ == "__main__":
    unittest.main()
