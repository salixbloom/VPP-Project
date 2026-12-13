"""Independently audit the full Spokane household and grid records against pinned source targets."""

import argparse
from collections import Counter, defaultdict
from csv import DictReader
from math import fsum, isclose
from pathlib import Path


# Compare the two source vocabularies at common detail. These tables are independent
# of the C# sampler so a category or proxy regression in that code is observable here.
STOCK_BANDS = {
    "structure": {
        "Single-Family Detached": "detached", "Single-Family Attached": "attached",
        "Multi-Family with 2 - 4 Units": "small multifamily",
        "Multi-Family with 5+ Units": "large multifamily", "Mobile Home": "mobile",
    },
    "vintage": {},
    "heating_fuel": {},
    "tenure": {"Owner": "owner", "Renter": "renter", "": "unknown"},
}
ACS_BANDS = {
    "structure": {
        "1-detached": "detached", "1-attached": "attached", "2": "small multifamily",
        "3-4": "small multifamily", "5-9": "large multifamily",
        "10-19": "large multifamily", "20-49": "large multifamily",
        "50+": "large multifamily", "mobile-home": "mobile",
    },
    "vintage": {
        "2020+": "2010s", "2010-2019": "2010s", "2000-2009": "2000-09",
        "1990-1999": "1980-99", "1980-1989": "1980-99", "1970-1979": "1960-79",
        "1960-1969": "1960-79", "1950-1959": "1940-59", "1940-1949": "1940-59",
        "pre-1940": "<1940",
    },
    "heating_fuel": {
        "utility-gas": "Natural Gas", "bottled-gas": "Propane", "electricity": "Electricity",
        "fuel-oil": "Fuel Oil", "coal": "Other Fuel", "wood": "Other Fuel",
        "solar": "Other Fuel", "other": "Other Fuel", "none": "None",
    },
    "tenure": {},
}
PROXY_COLUMNS = {
    "structure": "structure_proxy", "vintage": "vintage_proxy",
    "heating_fuel": "fuel_proxy", "tenure": "tenure_proxy",
}


def rows(path):
    with path.open(encoding="utf-8", newline="") as source:
        yield from DictReader(source)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def verify(source, output):
    targets = {
        (row["tract_geoid"], row["dimension"], row["category"]): int(row["city_estimate"])
        for row in rows(source / "tract-housing.csv")
    }
    tract_totals = {tract: count for (tract, dimension, _), count in targets.items()
                    if dimension == "households"}
    require(len(tract_totals) == 71 and sum(tract_totals.values()) == 97_446,
            "expected the pinned ACS count of 97,446 occupied homes in 71 tracts")

    pumas = defaultdict(set)
    for row in rows(source / "tract-pumas.csv"):
        pumas[row["tract_geoid"]].add(row["puma_geoid_2010"])
    donors = {row["building_id"]: row for row in rows(source / "resstock-candidates.csv")}
    fuel_support = {(donor["puma_geoid_2010"], donor["heating_fuel"]) for donor in donors.values()}

    observed = Counter()
    assigned_bands = defaultdict(Counter)
    donor_bands = defaultdict(Counter)
    proxies = Counter()
    home_kw = []
    for index, row in enumerate(rows(output / "homes.csv"), start=1):
        tract, donor, puma = row["tract_geoid"], row["building_id"], row["puma_geoid_2010"]
        require(int(row["home_id"]) == index, f"home ID out of order at row {index}")
        stock = donors.get(donor)
        require(stock is not None and stock["puma_geoid_2010"] == puma and puma in pumas[tract],
                f"home {index} donor is outside its tract PUMAs")
        for axis, column in PROXY_COLUMNS.items():
            target = ACS_BANDS[axis].get(row[axis], row[axis])
            donor_band = STOCK_BANDS[axis].get(stock[axis], stock[axis])
            proxy = target != donor_band or (axis == "vintage" and row[axis] == "2020+")
            require(row[column] == str(int(proxy)), f"wrong {column} for home {index}")
            if proxy and axis == "heating_fuel":
                require(not any((eligible, target) in fuel_support for eligible in pumas[tract]),
                        f"home {index} substitutes heating fuel despite a compatible donor")
            proxies[axis] += proxy
            assigned_bands[axis, tract][target] += 1
            donor_bands[axis, tract][donor_band] += 1
        observed[tract, "households", "all"] += 1
        for dimension, col in (("structure", "structure"), ("vintage", "vintage"),
                               ("heating-fuel", "heating_fuel"), ("tenure", "tenure")):
            observed[tract, dimension, row[col]] += 1
        peak = float(row["design_kw"])
        require(0 < peak < float("inf"), f"home {index} design peak is invalid")
        home_kw.append(peak)
    require(observed == Counter(targets), "household records differ from the ACS targets")

    levels = defaultdict(list)
    for row in rows(output / "grid.csv"):
        levels[row["level"]].append(row)
    require(set(levels) == {"transformer", "circuit", "substation"}, "wrong grid levels")
    child_kw, child_parents = home_kw, None
    largest_utilization = {}
    for level in ("transformer", "circuit", "substation"):
        offset = 0
        parent_kw, parent_ids = [], []
        max_utilization = 0.0
        for index, row in enumerate(levels[level], start=1):
            count = int(row["child_count"])
            require(int(row["id"]) == index and int(row["first_child_id"]) == offset + 1
                    and count > 0 and offset + count <= len(child_kw),
                    f"{level} {index} has invalid child coverage")
            if child_parents is not None:
                require(all(parent == index for parent in child_parents[offset:offset + count]),
                        f"{level} {index} has inconsistent parent IDs")
            actual = fsum(child_kw[offset:offset + count])
            rating = int(row["rating_kw"])
            require(isclose(actual, float(row["design_kw"]), rel_tol=1e-12)
                    and actual <= 0.8 * rating + 1e-8,
                    f"{level} {index} is over capacity or has an incorrect design peak")
            max_utilization = max(max_utilization, actual / rating)
            offset += count
            parent_kw.append(actual)
            parent_ids.append(int(row["parent_id"]))
        require(offset == len(child_kw), f"{level} does not cover all children")
        child_kw, child_parents = parent_kw, parent_ids
        largest_utilization[level] = max_utilization
    require(child_parents is not None and not any(child_parents), "a substation has a parent")

    print(f"{len(home_kw):,} homes match every assigned ACS tract category")
    for axis in PROXY_COLUMNS:
        def share_difference(tract):
            return (assigned_bands[axis, tract] - donor_bands[axis, tract]).total() / tract_totals[tract]

        worst = max((tract for tract, count in sorted(tract_totals.items()) if count), key=share_difference)
        print(f"{axis}: {proxies[axis]:,} donor proxies; largest tract donor margin gap "
              f"{share_difference(worst):.2%} in {worst}")
    for level, utilization in largest_utilization.items():
        print(f"{len(levels[level]):,} {level} rows, maximum design utilization {utilization:.2%}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("package", type=Path)
    args = parser.parse_args()
    try:
        verify(args.source, args.package)
    except (ValueError, OSError) as error:
        parser.exit(1, f"verify-spokane: {error}\n")
