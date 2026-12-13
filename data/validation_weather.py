"""Prepare pinned Spokane validation weather and its warm-up and interpolation edges."""

import argparse
import csv
from datetime import UTC, datetime
from pathlib import Path

from spokane import SOLAR_SHA256, SOURCES, download, verify, write_csv
from weather import build_temperature


NOAA = tuple(
    (f"kgeg-{year}.csv", f"https://noaa-global-hourly-pds.s3.amazonaws.com/{year}/72785024157.csv", digest)
    for year, digest in (
        (2020, "ef723849e0f4d655298c6ca6a0aee60e6f5b1e1068bb004e35ce999ae87fcb9a"),
        (2022, "c5b3940303bdfd872836064932a25d7692fc9de101975a20075a4cc005eb654e"),
        (2023, "b990d4088cf5ea7554360c86e17ce0aafb1a3937940527390c35ea9e20f54be6"),
        (2024, "78ea8c3639c8e5edf0db871bb7f95636e708a9159ac6b9062c754a52e96fa668"),
    )
)
ARCHIVES = (
    ("2020-edge", datetime(2020, 12, 28, tzinfo=UTC), 96,
     '"f96dd88cf20a101152bf496adc1d8863-7861"', 2109942268734,
     "908f35258d54358a33e5eb42349667afcbe5ddcd4cb0ae73f081e4b526bd7d16"),
    ("2022-edge", datetime(2022, 1, 1, tzinfo=UTC), 2,
     '"5b62a18fc9713f18d1250f15f08dd300-7861"', 2109942267678,
     "044758c949bcef2e3d5d83126859841635391be72fb0fb9a107d99a1545a1fd8"),
    ("2023-edge", datetime(2023, 12, 28, tzinfo=UTC), 96,
     '"39049458f612f439277c56e40439d56b-7861"', 2109942257438,
     "4bf23e74b6a8d5e0282efbb15e735a35c21e5a15cd3855c80333267e2d62f702"),
    ("2024-jan", datetime(2024, 1, 1, tzinfo=UTC), 792,
     '"4df85a42d05835d00c7ba2cbcbbd4285-7861"', 2109942265302,
     "d22fda28349b290a4c02639bec5352e687e3ccd7424f3e1df2ff5f6f1637ef19"),
)
GHI = ("utc", "ghi_w_per_m2")


def read_solar(path, digest):
    verify(path, digest, path.name)
    with path.open(encoding="ascii", newline="") as source:
        rows = csv.reader(source)
        if tuple(next(rows, ())) != GHI:
            raise ValueError(f"{path.name}: unexpected solar columns")
        return list(rows)


def build(raw, output):
    extra = raw / "validation-weather"
    noaa_sources = {name: (extra / name, digest) for name, _, digest in NOAA}
    name, _, digest = next(source for source in SOURCES if source[0] == "kgeg-2021.csv")
    noaa_sources[name] = raw / name, digest
    irradiance = {name: read_solar(extra / f"nsrdb-kgeg-{name}.csv", digest)
                  for name, _, _, _, _, digest in ARCHIVES}
    irradiance["2021"] = read_solar(raw / "nsrdb-kgeg-2021.csv", SOLAR_SHA256)
    cases = (
        (2021, (2020, 2021, 2022), ("2020-edge", "2021", "2022-edge"), "2020-12-28", "2022-01-02"),
        (2024, (2023, 2024), ("2023-edge", "2024-jan"), "2023-12-28", "2024-02-03"),
    )
    for year, temperature_years, solar_keys, first, end in cases:
        temperature = []
        for temperature_year in temperature_years:
            path, digest = noaa_sources[f"kgeg-{temperature_year}.csv"]
            verify(path, digest, path.name)
            temperature.extend(row for row in build_temperature(path) if first <= row[0] < end)
        destination = output / f"weather-{year}"
        destination.mkdir(parents=True, exist_ok=True)
        write_csv(destination / "kgeg-temperature.csv", ("utc", "outdoor_c"), temperature)
        write_csv(destination / "kgeg-irradiance.csv", GHI,
                  (row for key in solar_keys for row in irradiance[key]))
        print(f"{year}: {len(temperature):,} temperature observations and "
              f"{sum(len(irradiance[key]) for key in solar_keys):,} irradiance hours")


def download_solar(raw):
    from solar import ARCHIVE, fetch_hours

    extra = raw / "validation-weather"
    extra.mkdir(parents=True, exist_ok=True)
    for name, start, hours, etag, size, digest in ARCHIVES:
        destination = extra / f"nsrdb-kgeg-{name}.csv"
        if destination.exists():
            verify(destination, digest, destination.name)
            continue
        url = ARCHIVE.replace("2021.h5", f"{start.year}.h5")
        write_csv(destination, GHI, fetch_hours(url, etag, size, start, hours), digest)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("download", "download-solar", "build"))
    parser.add_argument("--raw", type=Path, default=Path("raw"))
    parser.add_argument("--output", type=Path, default=Path("cache/validation"))
    args = parser.parse_args()
    try:
        if args.command == "download":
            download(args.raw / "validation-weather", NOAA)
        elif args.command == "download-solar":
            download_solar(args.raw)
        else:
            build(args.raw, args.output)
    except (OSError, ValueError) as error:
        parser.exit(1, f"validation_weather: {error}\n")


if __name__ == "__main__":
    main()
