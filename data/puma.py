"""Map 2020 ACS tracts to the 2010 PUMAs in the ResStock metadata."""

import csv
from collections import Counter
from pathlib import Path


def puma_shares(tract_puma_rows, tract_overlap_rows, tract_ids, candidate_pumas):
    puma_by_tract = {
        row["STATEFP"] + row["COUNTYFP"] + row["TRACTCE"]: row["STATEFP"] + row["PUMA5CE"]
        for row in tract_puma_rows if row["STATEFP"] == "53"
    }
    areas = {tract: Counter() for tract in sorted(tract_ids)}
    for row in tract_overlap_rows:
        tract = row["GEOID_TRACT_20"]
        if tract not in areas:
            continue
        area = int(row["AREALAND_PART"])
        if area <= 0:
            continue
        puma = puma_by_tract.get(row["GEOID_TRACT_10"])
        if puma not in candidate_pumas:
            raise ValueError(f"{tract}: overlapping PUMA {puma} has no ResStock candidates")
        areas[tract][puma] += area
    for tract, overlaps in areas.items():
        total = overlaps.total()
        if total <= 0:
            raise ValueError(f"{tract}: no 2010 PUMA land overlap")
        for puma, area in sorted(overlaps.items()):
            yield tract, puma, area, total


def build_tract_pumas(raw: Path, tract_ids, candidate_pumas):
    with (raw / "2010_Census_Tract_to_2010_PUMA.txt").open(encoding="utf-8-sig", newline="") as tracts:
        with (raw / "tab20_tract20_tract10_st53.txt").open(encoding="utf-8-sig", newline="") as overlap:
            return list(puma_shares(csv.DictReader(tracts), csv.DictReader(overlap, delimiter="|"),
                                    tract_ids, candidate_pumas))
