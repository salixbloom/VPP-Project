"""Turn verified NOAA ISD reports into timestamped air temperature observations."""

import csv
from datetime import datetime
from decimal import Decimal

# Prefer routine airport METAR reports when a synoptic or special report overlaps.
REPORT_ORDER = {"FM-15": 0, "FM-16": 1, "FM-12": 2}
ACCEPTED_TEMPERATURE_QUALITY = {"0", "1", "4", "5"}


def build_temperature(path):
    samples = {}
    with path.open(encoding="utf-8", newline="") as source:
        rows = csv.DictReader(source)
        if not {"STATION", "DATE", "REPORT_TYPE", "TMP"}.issubset(rows.fieldnames or ()):
            raise ValueError("NOAA: missing Global Hourly columns")
        for row in rows:
            if row["STATION"] != "72785024157":
                raise ValueError("NOAA: expected KGEG station 72785024157")
            report = row["REPORT_TYPE"]
            if report not in REPORT_ORDER:
                continue
            value, separator, quality = row["TMP"].partition(",")
            if not separator or quality not in ACCEPTED_TEMPERATURE_QUALITY or value == "+9999":
                continue
            timestamp = datetime.fromisoformat(row["DATE"])
            sample = REPORT_ORDER[report], int(value)
            if prior := samples.get(timestamp):
                if prior[0] == sample[0] and prior != sample:
                    raise ValueError(f"NOAA: conflicting {report} temperatures at {timestamp}")
                if prior[0] <= sample[0]:
                    continue
            samples[timestamp] = sample
    if not samples:
        raise ValueError("NOAA: no valid KGEG air temperatures")
    return [(time.isoformat(timespec="seconds") + "Z", Decimal(samples[time][1]).scaleb(-1))
            for time in sorted(samples)]
