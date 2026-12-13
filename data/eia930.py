"""Build the pinned Avista EIA-930 demand baseline for Spokane validation."""

import argparse
import csv
from datetime import UTC, datetime, timedelta, timezone
from pathlib import Path
from typing import NamedTuple

from spokane import download, verify, write_csv


BA = "AVA"
EIA = "https://www.eia.gov/electricity/gridmonitor/sixMonthFiles/"
HOUR = timedelta(hours=1)
EIA_TIME = "%m/%d/%Y %I:%M:%S %p"
EIA_DATE = "%m/%d/%Y"
COLUMNS = (
    "Balancing Authority", "Data Date", "Local Time at End of Hour", "UTC Time at End of Hour",
    "Demand (MW)", "Demand (MW) (Imputed)", "Demand (MW) (Adjusted)",
)
OUTPUT_COLUMNS = ("utc_start", "demand_kw", "reported_demand_kw", "imputed_demand_kw")


class Window(NamedTuple):
    start: datetime
    end: datetime
    digest: str

    @property
    def source(self):
        name = f"EIA930_BALANCE_{self.start.year}_Jan_Jun.csv"
        return name, EIA + name, self.digest


WINDOWS = (
    Window(
        datetime(2021, 6, 1, tzinfo=timezone(-7 * HOUR)),
        datetime(2021, 7, 1, tzinfo=timezone(-7 * HOUR)),
        "40b183f333e0f3edc1b9a2ed48b792eff00fd477915dae79ce5784e862380f7f",
    ),
    Window(
        datetime(2024, 1, 1, tzinfo=timezone(-8 * HOUR)),
        datetime(2024, 2, 1, tzinfo=timezone(-8 * HOUR)),
        "26768c495c3ba987e29d79df2e40d4e741f9dbcff086f53c12ff774465756a10",
    ),
)


class DemandHour(NamedTuple):
    utc_start: datetime
    demand_kw: int
    reported_demand_kw: int | None
    imputed_demand_kw: int | None


def as_kw(value):
    return int(value.replace(",", "")) * 1000 if value else None


def read_demand(lines, start, end):
    """Select Avista, convert hour-end to UTC hour-start, and require exact coverage."""
    rows = csv.DictReader(lines)
    if not set(COLUMNS).issubset(rows.fieldnames or ()):
        raise ValueError("EIA-930: missing required demand or time columns")

    local_zone = start.tzinfo
    utc_start, utc_end = start.astimezone(UTC), end.astimezone(UTC)
    target = {}
    for row in rows:
        if row["Balancing Authority"] != BA:
            continue

        day = datetime.strptime(row["Data Date"], EIA_DATE).date()
        if not start.date() <= day < end.date():
            continue

        end_hour = datetime.strptime(row["UTC Time at End of Hour"], EIA_TIME).replace(tzinfo=UTC)
        hour = end_hour - HOUR
        local_end = datetime.strptime(row["Local Time at End of Hour"], EIA_TIME)
        if (not utc_start <= hour < utc_end or hour.minute or hour.second
                or hour.astimezone(local_zone).date() != day
                or end_hour.astimezone(local_zone).replace(tzinfo=None) != local_end):
            raise ValueError(f"EIA-930: inconsistent AVA timestamp on CSV line {rows.line_num}")

        if hour in target:
            raise ValueError(f"EIA-930: duplicate AVA hour {hour.isoformat()}")

        try:
            adjusted = as_kw(row["Demand (MW) (Adjusted)"])
            reported = as_kw(row["Demand (MW)"])
            imputed = as_kw(row["Demand (MW) (Imputed)"])
        except (AttributeError, ValueError) as error:
            raise ValueError(f"EIA-930: invalid demand on CSV line {rows.line_num}") from error

        if adjusted is None or adjusted <= 0:
            raise ValueError(f"EIA-930: invalid adjusted AVA demand for {hour.isoformat()}")

        target[hour] = DemandHour(hour, adjusted, reported, imputed)

    hour = utc_start
    while hour < utc_end:
        if hour not in target:
            raise ValueError(f"EIA-930: missing AVA hour {hour.isoformat()}")
        yield target[hour]
        hour += HOUR


def format_hour(row):
    return row.utc_start.strftime("%Y-%m-%dT%H:%M:%SZ"), *row[1:]


def build(raw, output):
    output.mkdir(parents=True, exist_ok=True)
    for window in WINDOWS:
        name, _, digest = window.source
        source = raw / name
        verify(source, digest, name)
        with source.open(encoding="utf-8-sig", newline="") as stream:
            hours = list(read_demand(stream, window.start, window.end))

        label = window.start.strftime("%Y-%m")
        write_csv(output / f"ava-{label}.csv", OUTPUT_COLUMNS, map(format_hour, hours))
        imputed = sum(row.imputed_demand_kw is not None for row in hours)
        peak = max(hours, key=lambda row: row.demand_kw)
        print(f"{label}: {len(hours):,} AVA hours, {imputed} EIA imputations, "
              f"peak {peak.demand_kw:,} kW at {peak.utc_start.isoformat()} (hour start)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("download", "build"))
    parser.add_argument("--raw", type=Path, default=Path("raw/eia930"))
    parser.add_argument("--output", type=Path, default=Path("cache/validation"))
    args = parser.parse_args()
    try:
        if args.command == "download":
            download(args.raw, sources=(window.source for window in WINDOWS))
        else:
            build(args.raw, args.output)
    except (OSError, ValueError) as error:
        parser.exit(1, f"eia930: {error}\n")


if __name__ == "__main__":
    main()
