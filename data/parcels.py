"""Turn Washington's open parcel layer into anonymous residential positions for Spokane.

`download` asks only for land-use codes and center points, never addresses or parcel numbers.
`build` works offline. The source is replaced over time, so the built file is committed and
`build` checks the cached download against the digest it came from.
"""

import argparse
import csv
import json
import math
import struct
from concurrent.futures import ThreadPoolExecutor
from hashlib import file_digest
from pathlib import Path
from urllib.parse import urlencode
from urllib.request import urlopen

LAYER = ("https://services.arcgis.com/jsIt88o09Q0r1j8h/ArcGIS/rest/services/"
         "Current_Parcels/FeatureServer/0/query")
WEST, SOUTH, EAST, NORTH = -117.565, 47.588, -117.303, 47.759
# Department of Revenue codes: one house, 2-4 units, 5 or more units, condominiums.
RESIDENTIAL = (11, 12, 13, 14)
WHERE = f"FIPS_NR='063' AND LANDUSE_CD IN ({','.join(map(str, RESIDENTIAL))})"
PAGE = 2000
RAW = "spokane-parcel-centers.csv"
RAW_SHA256 = "7dd27850700f65c46ba72eef14a3399d423d05d1fe48e3e74cb29f149a54e457"
# Positions are rounded to this many meters, which also keeps them off any one front door.
CELL_M = 10
METERS_PER_DEGREE = 111_320


def query(**extra):
    parameters = {
        "f": "json", "where": WHERE, "inSR": 4326, "outSR": 4326,
        "geometry": f"{WEST},{SOUTH},{EAST},{NORTH}", "geometryType": "esriGeometryEnvelope",
        "spatialRel": "esriSpatialRelIntersects", **extra,
    }
    with urlopen(f"{LAYER}?{urlencode(parameters)}", timeout=90) as response:
        reply = json.load(response)
    if "error" in reply:
        raise ValueError(f"The parcel service refused the query: {reply['error']}")
    return reply


def page(offset):
    reply = query(outFields="LANDUSE_CD", returnGeometry="false", returnCentroid="true",
                  orderByFields="OBJECTID", resultOffset=offset, resultRecordCount=PAGE)
    return [(f"{item['centroid']['x']:.6f}", f"{item['centroid']['y']:.6f}", item["attributes"]["LANDUSE_CD"])
            for item in reply["features"] if item.get("centroid")]


def download(raw):
    raw.mkdir(parents=True, exist_ok=True)
    destination = raw / RAW
    if destination.exists():
        print(f"{destination} is already cached")
        return
    expected = query(returnCountOnly="true")["count"]
    with ThreadPoolExecutor(4) as workers:
        rows = [row for part in workers.map(page, range(0, expected, PAGE)) for row in part]
    if len(rows) < expected * 0.99:
        raise ValueError(f"Only {len(rows):,} of {expected:,} parcels arrived")
    temporary = destination.with_suffix(".tmp")
    with temporary.open("w", encoding="utf-8", newline="") as output:
        writer = csv.writer(output, lineterminator="\n")
        writer.writerow(["longitude", "latitude", "land_use"])
        writer.writerows(sorted(rows))
    temporary.replace(destination)
    with destination.open("rb") as source:
        print(f"{len(rows):,} of {expected:,} parcels, SHA-256 {file_digest(source, 'sha256').hexdigest()}")


def cells(rows):
    """Distinct (east, south) cells from the north-west corner, in map order."""
    scale = math.cos(math.radians((SOUTH + NORTH) / 2))
    found = set()
    for longitude, latitude in rows:
        if WEST <= longitude <= EAST and SOUTH <= latitude <= NORTH:
            found.add((round((NORTH - latitude) * METERS_PER_DEGREE / CELL_M),
                       round((longitude - WEST) * METERS_PER_DEGREE * scale / CELL_M)))
    return [(east, south) for south, east in sorted(found)]


def build(raw, output):
    source_path = raw / RAW
    with source_path.open("rb") as source:
        if file_digest(source, "sha256").hexdigest() != RAW_SHA256:
            raise ValueError("The cached parcels differ from the ones the committed file was built from")
    with source_path.open(encoding="utf-8", newline="") as source:
        positions = cells((float(row["longitude"]), float(row["latitude"])) for row in csv.DictReader(source))
    output.write_bytes(b"".join(struct.pack("<HH", *position) for position in positions))
    print(f"{len(positions):,} positions, {max(p[0] for p in positions) * CELL_M / 1000:.2f} km across, "
          f"{max(p[1] for p in positions) * CELL_M / 1000:.2f} km down")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("download", "build"))
    parser.add_argument("--output", type=Path, default=Path("cache/spokane-homes.bin"))
    arguments = parser.parse_args()
    raw = Path("raw")
    if arguments.action == "download":
        download(raw)
    else:
        arguments.output.parent.mkdir(parents=True, exist_ok=True)
        build(raw, arguments.output)


if __name__ == "__main__":
    main()
