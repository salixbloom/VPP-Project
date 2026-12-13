import csv
from datetime import timedelta
from decimal import Decimal
from fractions import Fraction
from io import StringIO
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from puma import puma_shares
from resstock import THERMOSTAT_FIELDS, build_candidates, thermostat_hours
from solar import HOURS, START_UTC, hourly_ghi
from spokane import verify
from tract_housing import city_household_counts, city_housing_shares, read_acs, round_counts, tract_rows
from weather import build_temperature


class SpokaneInputs(unittest.TestCase):
    def test_block_shares_use_housing_not_number_of_blocks(self):
        def block(geocode, place, units, component="00"):
            row = [""] * 97
            row[2], row[4], row[9], row[29], row[91] = "750", component, geocode, place, units
            return "|".join(row) + "\n"

        blocks = [
            block("530630001001000", "67000", "25"),
            block("530630001001001", "99999", "75"),
            block("530630001001000", "67000", "100", "A0"),
            block("530630002001000", "67000", "50"),
            block("530630003001000", "67000", "0"),
        ]
        self.assertEqual(city_housing_shares(blocks),
                         {"53063000100": Fraction(1, 4), "53063000200": Fraction(1)})

    def test_place_calibration_preserves_whole_tracts_and_caps_split_tracts(self):
        shares = {"whole": Fraction(1), "near": Fraction(99, 100), "partial": Fraction(1, 5)}
        self.assertEqual(city_household_counts({"whole": 2, "near": 3, "partial": 5}, shares, 8),
                         {"whole": 2, "near": 3, "partial": 3})
        with self.assertRaisesRegex(ValueError, "cannot be reconciled"):
            city_household_counts({"whole": 2, "near": 3, "partial": 5}, shares, 1)

    def test_acs_keeps_zero_and_rejects_missing_estimates(self):
        header = "GEO_ID|B25040_E001|B25040_M001|B25040_E002\n"
        self.assertEqual(read_acs(StringIO(header + "tract|4|999|0\n"), "B25040", {"tract"}, 2),
                         {"tract": (4, 0)})
        for value in ("", "-666666666"):
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, "estimate for tract"):
                read_acs(StringIO(header + f"tract|4|999|{value}\n"), "B25040", {"tract"}, 2)
        with self.assertRaisesRegex(ValueError, "duplicate geography"):
            read_acs(StringIO(header + "tract|4|999|0\n" * 2), "B25040", {"tract"}, 2)

    def test_household_margins_balance_and_rounding_breaks_ties_by_order(self):
        housing = (10, 5, 5, *[0] * 9, 5, 5, *[0] * 9)
        fuel = (10, 5, 5, *[0] * 7)
        rows = list(tract_rows("53063000100", 3, housing, housing, fuel))
        self.assertEqual([row for row in rows if row[1] == "tenure"],
                         [("53063000100", "tenure", "owner", 5, 2),
                          ("53063000100", "tenure", "renter", 5, 1)])
        self.assertEqual(round_counts([Fraction(3, 2), Fraction(3, 2)], 3), [2, 1])
        for dimension in ("structure", "vintage", "heating-fuel", "tenure"):
            self.assertEqual(sum(row[-1] for row in rows if row[1] == dimension), 3)
        with self.assertRaisesRegex(ValueError, "household totals disagree"):
            list(tract_rows("53063000100", 3, housing, housing, (9, *fuel[1:])))

    def test_crosswalk_retains_both_pumas_and_excludes_water_only_overlaps(self):
        old = csv.DictReader(StringIO(
            "STATEFP,COUNTYFP,TRACTCE,PUMA5CE\n53,063,000100,10501\n53,063,000200,10502\n"
        ))
        overlaps = csv.DictReader(StringIO(
            "GEOID_TRACT_20|GEOID_TRACT_10|AREALAND_PART\n"
            "53063000001|53063000100|3\n53063000001|53063000200|7\n"
            "53063000001|53063000300|0\n"
        ), delimiter="|")
        self.assertEqual(list(puma_shares(old, overlaps, {"53063000001"}, {"5310501", "5310502"})),
                         [("53063000001", "5310501", 3, 10), ("53063000001", "5310502", 7, 10)])

    def test_resstock_maps_gisjoin_and_preserves_unknown_tenure(self):
        with TemporaryDirectory() as directory:
            file = Path(directory) / "stock.csv"
            file.write_text(
                "bldg_id,in.county,in.puma,weight,in.geometry_building_type_recs,"
                "in.vintage_acs,in.heating_fuel,in.tenure,in.hvac_heating_type,"
                "out.electricity.summer.peak.kw,out.electricity.winter.peak.kw,"
                + ",".join(THERMOSTAT_FIELDS) + "\n"
                "2,G5300630,G53010502,252.3,Single-Family Detached,<1940,Electricity,Not Available,"
                "Ducted Heat Pump,3.2,7.5,68F,No,0F,None,77F,No,0F,None\n"
                "3,G5300610,G53011703,252.3,Single-Family Detached,<1940,Electricity,Owner,"
                "Ducted Heating,2.3,9.4,68F,No,0F,None,77F,No,0F,None\n",
                encoding="utf-8",
            )
            constant = "|".join(("20.000", "25.000") * 24)
            self.assertEqual(build_candidates(file),
                             [(2, "5310502", Decimal("252.3"), "Single-Family Detached", "<1940",
                               "Electricity", "", "heat-pump", Decimal("7.5"), constant, constant)])

    def test_resstock_thermostats_follow_donor_shift_and_weekend(self):
        row = {
            "in.heating_setpoint": "68F", "in.heating_setpoint_has_offset": "Yes",
            "in.heating_setpoint_offset_magnitude": "6F", "in.heating_setpoint_offset_period": "Day and Night -2h",
            "in.cooling_setpoint": "77F", "in.cooling_setpoint_has_offset": "Yes",
            "in.cooling_setpoint_offset_magnitude": "2F", "in.cooling_setpoint_offset_period": "Night Setback",
        }
        weekday, weekend = (tuple(map(Decimal, profile.split("|"))) for profile in thermostat_hours(row))
        self.assertEqual((weekday[6 * 2], weekday[7 * 2], weekday[14 * 2], weekday[15 * 2]),
                         (20, Decimal("16.667"), Decimal("16.667"), 20))
        self.assertEqual(weekend[8 * 2], 20)
        self.assertEqual((weekday[6 * 2 + 1], weekday[7 * 2 + 1]), (Decimal("23.889"), 25))
        row["in.cooling_setpoint_offset_period"] = "Unrecognized"
        with self.assertRaisesRegex(ValueError, "offset period"):
            thermostat_hours(row)

    def test_noaa_prefers_metar_and_drops_missing_or_suspect_temperatures(self):
        with TemporaryDirectory() as directory:
            file = Path(directory) / "kgeg.csv"
            file.write_text(
                'STATION,DATE,REPORT_TYPE,TMP\n'
                '72785024157,2021-01-01T01:00:00,FM-12,"+0040,1"\n'
                '72785024157,2021-01-01T00:53:00,FM-15,"+9999,9"\n'
                '72785024157,2021-01-01T01:00:00,FM-15,"-0050,5"\n'
                '72785024157,2021-01-01T02:00:00,FM-15,"+0200,2"\n',
                encoding="utf-8",
            )
            self.assertEqual(build_temperature(file), [("2021-01-01T01:00:00Z", Decimal("-5.0"))])

    def test_solar_averages_five_minute_values_on_utc_hours(self):
        timestamps = [(START_UTC + timedelta(minutes=5 * index)).isoformat().encode()
                      for index in range(HOURS * 12)]
        readings = [0] * (HOURS * 12)
        readings[:12] = range(12)
        hours = list(hourly_ghi(timestamps, readings))
        self.assertEqual(hours[0], ("2021-01-01T00:00:00Z", "5.50"))
        self.assertEqual(hours[-1], ("2021-12-31T23:00:00Z", "0.00"))
        with self.assertRaisesRegex(ValueError, "complete non-leap year"):
            list(hourly_ghi(timestamps[:-1], readings))
        timestamps[12] = timestamps[11]
        with self.assertRaisesRegex(ValueError, "invalid UTC timestamp at row 13"):
            list(hourly_ghi(timestamps, readings))

    def test_corrupt_source_is_rejected(self):
        with TemporaryDirectory() as directory:
            file = Path(directory) / "source"
            file.write_bytes(b"partial data")
            with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
                verify(file, "0" * 64, file.name)


if __name__ == "__main__":
    unittest.main()
