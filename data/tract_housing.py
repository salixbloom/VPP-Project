"""2024 ACS housing estimates for the portions of tracts inside Spokane city."""

import csv
from collections import Counter
from fractions import Fraction
from io import TextIOWrapper
from zipfile import ZipFile

# Washington, Spokane County, Spokane incorporated place.
COUNTY = "53063"
PLACE = "67000"
ACS_TRACT_PREFIX = "1400000US"
ACS_PLACE = "1600000US53" + PLACE
STRUCTURES = (
    "1-detached", "1-attached", "2", "3-4", "5-9", "10-19", "20-49", "50+",
    "mobile-home", "other",
)
VINTAGES = (
    "2020+", "2010-2019", "2000-2009", "1990-1999", "1980-1989", "1970-1979",
    "1960-1969", "1950-1959", "1940-1949", "pre-1940",
)
FUELS = (
    "utility-gas", "bottled-gas", "electricity", "fuel-oil", "coal", "wood",
    "solar", "other", "none",
)


def city_housing_shares(lines):
    """Weight split tracts by their in-city share of 2020 block housing units."""
    in_city = Counter()
    county = Counter()
    for fields in csv.reader(lines, delimiter="|", quoting=csv.QUOTE_NONE):
        if fields[2] != "750" or fields[4] != "00" or fields[9][:5] != COUNTY:
            continue
        tract = fields[9][:11]
        units = int(fields[91])  # HU100, 2020 PL geographic header.
        county[tract] += units
        if fields[29] == PLACE:  # Incorporated-place FIPS.
            in_city[tract] += units
    return {tract: Fraction(in_city[tract], county[tract])
            for tract in sorted(in_city) if in_city[tract]}


def read_acs(lines, table, geographies, width):
    """Read estimates by documented ACS field name. A missing estimate is never a zero."""
    records = {}
    rows = csv.DictReader(lines, delimiter="|", quoting=csv.QUOTE_NONE)
    columns = [f"{table}_E{index:03}" for index in range(1, width + 1)]
    if not {"GEO_ID", *columns}.issubset(rows.fieldnames or ()):
        raise ValueError(f"{table}: missing ACS estimate columns")
    for row in rows:
        geography = row["GEO_ID"]
        if geography not in geographies:
            continue
        if geography in records:
            raise ValueError(f"{table}: duplicate geography {geography}")
        try:
            values = tuple(int(row[column]) for column in columns)
        except (ValueError, TypeError):
            raise ValueError(f"{table}: missing estimate for {geography}") from None
        if min(values) < 0:
            raise ValueError(f"{table}: suppressed estimate for {geography}")
        records[geography] = values
    if missing := geographies - records.keys():
        raise ValueError(f"{table}: missing geographies {', '.join(sorted(missing))}")
    return records


def round_counts(exact, total):
    """Largest remainder with input order breaking ties."""
    rounded = [int(value) for value in exact]
    order = sorted(range(len(exact)), key=lambda index: rounded[index] - exact[index])
    remaining = total - sum(rounded)
    if not 0 <= remaining <= len(order):
        raise ValueError("cannot reconcile category counts with the requested total")
    for index in order[:remaining]:
        rounded[index] += 1
    return rounded


def city_household_counts(tract_totals, shares, place_total):
    counts = {tract: tract_totals[tract] for tract, share in shares.items() if share == 1}
    split = [tract for tract, share in shares.items() if share < 1]
    remaining = place_total - sum(counts.values())
    if not 0 <= remaining <= sum(tract_totals[tract] for tract in split):
        raise ValueError("ACS place total cannot be reconciled with whole and split tracts")
    while split:
        weights = {tract: tract_totals[tract] * shares[tract] for tract in split}
        weight_sum = sum(weights.values())
        exact = {tract: weight * remaining / weight_sum if remaining else Fraction(0)
                 for tract, weight in weights.items()}
        full = [tract for tract in split if exact[tract] > tract_totals[tract]]
        if not full:
            counts.update(zip(split, round_counts(list(exact.values()), remaining), strict=True))
            break
        for tract in full:
            # A near-complete tract can saturate when the city total needs extra households.
            # Redistribute its excess within the other split tracts.
            counts[tract] = tract_totals[tract]
            remaining -= counts[tract]
            split.remove(tract)
    return counts


def tract_rows(tract, city_count, structure, vintage, fuel):
    estimate, owners = structure[:2]
    renters = structure[12]
    if (vintage[0] != estimate or fuel[0] != estimate
            or vintage[1] != owners or vintage[12] != renters
            or owners + renters != estimate):
        raise ValueError(f"{tract}: ACS household totals disagree")
    yield tract, "households", "all", estimate, city_count
    dimensions = (
        ("structure", STRUCTURES, [owner + renter for owner, renter in
                                   zip(structure[2:12], structure[13:], strict=True)]),
        ("vintage", VINTAGES, [owner + renter for owner, renter in
                              zip(vintage[2:12], vintage[13:], strict=True)]),
        ("heating-fuel", FUELS, fuel[1:]),
        ("tenure", ("owner", "renter"), (owners, renters)),
    )
    for dimension, labels, counts in dimensions:
        if sum(counts) != estimate:
            raise ValueError(f"{tract}: {dimension} estimates do not sum to household total")
        exact = [Fraction(count * city_count, estimate) if estimate else Fraction(0)
                 for count in counts]
        for label, count, adjusted in zip(labels, counts, round_counts(exact, city_count), strict=True):
            yield tract, dimension, label, count, adjusted


def build_housing(raw):
    with ZipFile(raw / "wa2020.pl.zip") as redistricting:
        with TextIOWrapper(redistricting.open("wageo2020.pl"), encoding="latin-1") as header:
            shares = city_housing_shares(header)
    if not shares:
        raise ValueError("no 2020 housing units found for Spokane city")

    geographies = [ACS_TRACT_PREFIX + tract for tract in shares]
    estimates = []
    for table, width in (("B25032", 23), ("B25036", 23), ("B25040", 10)):
        with (raw / f"acsdt5y2024-{table.lower()}.dat").open(encoding="utf-8", newline="") as data:
            estimates.append(read_acs(data, table, {*geographies, ACS_PLACE}, width))
    structures = estimates[0]
    if len({table[ACS_PLACE][0] for table in estimates}) != 1:
        raise ValueError("ACS Spokane place household totals disagree")

    # Keep the published estimates for whole tracts and allocate the place total remainder
    # among split tracts using their housing shares.
    totals = {tract: structures[ACS_TRACT_PREFIX + tract][0] for tract in shares}
    counts = city_household_counts(totals, shares, structures[ACS_PLACE][0])
    return [row for tract, geography in zip(shares, geographies, strict=True)
            for row in tract_rows(tract, counts[tract], *(table[geography] for table in estimates))]
