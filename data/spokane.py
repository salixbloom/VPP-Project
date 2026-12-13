"""Cache pinned public inputs and build the offline Phase 1.7 datasets."""

import argparse
import csv
from hashlib import file_digest
from pathlib import Path
from shutil import copyfileobj
from tempfile import NamedTemporaryFile
from urllib.request import urlopen

from tract_housing import build_housing
from weather import build_temperature
from resstock import build_candidates
from puma import build_tract_pumas

ACS = "https://www2.census.gov/programs-surveys/acs/summary_file/2024/table-based-SF/data/5YRData/"
PL = "https://www2.census.gov/programs-surveys/decennial/2020/data/01-Redistricting_File--PL_94-171/Washington/"
RESSTOCK = (
    "https://oedi-data-lake.s3.amazonaws.com/nrel-pds-building-stock/"
    "end-use-load-profiles-for-us-building-stock/2024/resstock_amy2018_release_2/"
    "metadata_and_annual_results/by_state/state=WA/csv/"
)
SOLAR_FILE = "nsrdb-kgeg-2021.csv"
SOLAR_SHA256 = "6cc022b933329084236f99ee65baff9186b6d4c87cae8b278b36a5b8f85baf13"
SOURCES = (
    ("acsdt5y2024-b25032.dat", ACS + "acsdt5y2024-b25032.dat",
     "b2fc3d65dc9ef405cf16f26d16bfc3bad14a5cc72b9dafbd7607850f54a4dd13"),
    ("acsdt5y2024-b25036.dat", ACS + "acsdt5y2024-b25036.dat",
     "e32283edb4a98b6e793e17772fb3d496d7b79f20ef84fd764332535d07e8e9be"),
    ("acsdt5y2024-b25040.dat", ACS + "acsdt5y2024-b25040.dat",
     "470470c2520a27748bd358527abd0088c5a252d541cd73a6112b6f914d4442d2"),
    ("wa2020.pl.zip", PL + "wa2020.pl.zip",
     "dde77f2db632a4af274a968c39a7ab58fac6cfd90718e4a72ec239b84980db5b"),
    ("2010_Census_Tract_to_2010_PUMA.txt",
     "https://www2.census.gov/geo/docs/maps-data/data/rel/2010_Census_Tract_to_2010_PUMA.txt",
     "3874b04b00b38d4b31d41de6fa799a9587778e9ade1a6ab10b02bb03a7f5a5ec"),
    ("tab20_tract20_tract10_st53.txt",
     "https://www2.census.gov/geo/docs/maps-data/data/rel2020/tract/tab20_tract20_tract10_st53.txt",
     "87f7bd8e49c2e602fd0e8620e6ea0b4342631bce14da222d2e8d7da5cbd684fd"),
    ("resstock-wa-2024.2.csv", RESSTOCK + "WA_baseline_metadata_and_annual_results.csv",
     "204d8cc4dd74d3df3ef3bcd9766191851389d66cd97b3ab0466da4a987218a59"),
    ("kgeg-2021.csv", "https://noaa-global-hourly-pds.s3.amazonaws.com/2021/72785024157.csv",
     "5b0fde1f1614b486c632f21c43e03a375e4d8b0a9243ae93dc84859fe84b8571"),
)


def verify(path, digest, name):
    with path.open("rb") as source:
        if file_digest(source, "sha256").hexdigest() != digest:
            raise ValueError(f"{name}: input differs from the pinned source (SHA-256 mismatch)")


def download(raw, sources=SOURCES):
    raw.mkdir(parents=True, exist_ok=True)
    for name, url, digest in sources:
        destination = raw / name
        if destination.exists():
            verify(destination, digest, name)
            continue
        with NamedTemporaryFile(dir=raw, delete=False) as target:
            temporary = Path(target.name)
        try:
            with urlopen(url, timeout=90) as source, temporary.open("wb") as target:
                copyfileobj(source, target)
            verify(temporary, digest, name)
            temporary.replace(destination)
        finally:
            temporary.unlink(missing_ok=True)


def write_csv(destination, header, rows, digest=None):
    with NamedTemporaryFile(
        dir=destination.parent, mode="w", encoding="utf-8", newline="", delete=False
    ) as output:
        temporary = Path(output.name)
    try:
        with temporary.open("w", encoding="utf-8", newline="") as output:
            writer = csv.writer(output, lineterminator="\n")
            writer.writerow(header)
            writer.writerows(rows)
        if digest is not None:
            verify(temporary, digest, destination.name)
        temporary.replace(destination)
    finally:
        temporary.unlink(missing_ok=True)


def build(raw, output):
    for name, _, digest in SOURCES:
        verify(raw / name, digest, name)
    solar_path = raw / SOLAR_FILE
    verify(solar_path, SOLAR_SHA256, solar_path.name)
    with solar_path.open(encoding="utf-8", newline="") as source:
        solar_header, *irradiance = csv.reader(source)
    housing = build_housing(raw)
    candidates = build_candidates(raw / "resstock-wa-2024.2.csv")
    pumas = build_tract_pumas(raw, {row[0] for row in housing}, {row[1] for row in candidates})
    temperature = build_temperature(raw / "kgeg-2021.csv")
    output.mkdir(parents=True, exist_ok=True)
    write_csv(output / "tract-housing.csv",
              ["tract_geoid", "dimension", "category", "tract_estimate", "city_estimate"], housing)
    write_csv(output / "resstock-candidates.csv",
              ["building_id", "puma_geoid_2010", "weight", "structure", "vintage",
               "heating_fuel", "tenure", "hvac", "peak_kw", "weekday_thermostat_c", "weekend_thermostat_c"], candidates)
    write_csv(output / "tract-pumas.csv",
              ["tract_geoid", "puma_geoid_2010", "overlap_land", "tract_land"], pumas)
    write_csv(output / "kgeg-temperature.csv", ["utc", "outdoor_c"], temperature)
    write_csv(output / "kgeg-irradiance.csv", solar_header, irradiance)
    households = sum(row[-1] for row in housing if row[1] == "households")
    tracts = sum(row[1] == "households" for row in housing)
    print(f"{households:,} estimated households in {tracts} tracts; "
          f"{len(candidates):,} ResStock candidates; {len(temperature):,} KGEG observations; "
          f"{len(irradiance):,} NSRDB hours")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("download", "download-solar", "build"))
    parser.add_argument("--raw", type=Path, default=Path("raw"))
    parser.add_argument("--output", type=Path, default=Path("cache/spokane"))
    args = parser.parse_args()
    try:
        if args.command == "download":
            download(args.raw)
        elif args.command == "download-solar":
            from solar import fetch

            args.raw.mkdir(parents=True, exist_ok=True)
            destination = args.raw / SOLAR_FILE
            if destination.exists():
                verify(destination, SOLAR_SHA256, destination.name)
            else:
                write_csv(destination, ["utc", "ghi_w_per_m2"], fetch(), SOLAR_SHA256)
        else:
            build(args.raw, args.output)
    except (OSError, ValueError) as error:
        parser.exit(1, f"spokane: {error}\n")


if __name__ == "__main__":
    main()
