"""Build the normalized PJM price series for PLAN-phase2.md 3.1.

Capacity (RPM Base Residual Auction, RTO zone) is genuinely public: PJM posts the auction
summary spreadsheet with no API key. Day-ahead energy, real-time energy and reserves are not -
they live behind PJM's Data Miner 2 API, which rejects anonymous calls and requires a free
account's subscription key. `download` fetches capacity unconditionally and fetches the other
three only when PJM_API_KEY is set; without it, it prints why they were skipped and leaves their
cache files absent rather than fabricating one. See decision 0061 and data/README.md.
"""

import argparse
import os
from datetime import UTC, datetime
from pathlib import Path
from urllib.request import Request, urlopen

from spokane import download as _download_pinned
from spokane import verify, write_csv

RPM_FILE = "rpm-auctions-resource-clearing-price-summary.xlsx"
RPM_URL = (
    "https://www.pjm.com/-/media/DotCom/markets-ops/rpm/rpm-auction-info/"
    + RPM_FILE
)
RPM_SHA256 = "a3085c23f498b3fa7ed3909d254e14ac3353dc616249efdef7546faba1e05e12"

API_BASE = "https://api.pjm.com/api/v1/"
KEYED_FEEDS = {
    "day_ahead_energy": ("da_hrl_lmps", "DayAheadEnergy"),
    "real_time_energy": ("rt_hrl_lmps", "RealTimeEnergy"),
    "reserves": ("sync_reserve_prelim_bill", "Reserves"),
}

OUTPUT_COLUMNS = ("product", "interval_start_utc", "interval_length_seconds", "price_usd")

XLSX_NS = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"


def download(raw):
    raw.mkdir(parents=True, exist_ok=True)
    _download_pinned(raw, sources=((RPM_FILE, RPM_URL, RPM_SHA256),))

    key = os.environ.get("PJM_API_KEY")
    if not key:
        print(
            "pjm: PJM_API_KEY not set - skipping day-ahead energy, real-time energy and "
            "reserves. Capacity (public, no key) was still fetched. Get a free key at "
            "https://www.pjm.com (Data Miner 2 account) to fetch the other three for real."
        )
        return

    for cache_name, (feed, _) in KEYED_FEEDS.items():
        url = f"{API_BASE}{feed}?rowCount=50000&startRow=1&format=csv"
        request = Request(url, headers={"Ocp-Apim-Subscription-Key": key})
        destination = raw / f"{cache_name}.csv"
        with urlopen(request, timeout=90) as response:
            destination.write_bytes(response.read())
        print(f"pjm: fetched {cache_name} from {feed}")


def _shared_strings(archive):
    import zipfile
    from xml.etree import ElementTree

    with zipfile.ZipFile(archive) as package:
        root = ElementTree.fromstring(package.read("xl/sharedStrings.xml"))
        strings = []
        for item in root.findall(f"{XLSX_NS}si"):
            texts = item.findall(f".//{XLSX_NS}t")
            strings.append("".join(t.text or "" for t in texts))

        sheet = ElementTree.fromstring(package.read("xl/worksheets/sheet1.xml"))
        return strings, sheet


def _cell_value(cell, strings):
    value = cell.find(f"{XLSX_NS}v")
    if value is None or value.text is None:
        return None
    if cell.get("t") == "s":
        return strings[int(value.text)]
    return value.text


def _column_letters(ref):
    return "".join(ch for ch in ref if ch.isalpha())


def read_capacity_rto(archive):
    """Yields (delivery_year_start, delivery_year_end, price) for each BRA's RTO clearing price.

    The sheet is a wide pivot: a "DY aa/bb" label row opens each delivery year, followed by one
    row per auction type (BRA, then any incremental auctions) with per-zone columns. Only the
    first BRA row in each block is read - PJM always lists that delivery year's headline
    Base-Residual-Auction product (CP where it exists, else Annual, else the legacy single
    product) before any secondary product split (BASE GEN/BASE DR-EE, Ext Summer, Limited).
    """
    strings, sheet = _shared_strings(archive)
    current_dy = None
    for row in sheet.find(f"{XLSX_NS}sheetData").findall(f"{XLSX_NS}row"):
        cells = {}
        for cell in row.findall(f"{XLSX_NS}c"):
            cells[_column_letters(cell.get("r"))] = _cell_value(cell, strings)

        label = cells.get("A")
        if label and label.startswith("DY"):
            current_dy = label
        elif label == "BRA" and current_dy is not None:
            start, end = _delivery_year_bounds(current_dy)
            price = cells.get("C")
            if price is not None:
                yield start, end, float(price)
            current_dy = None  # only the first BRA row per block


def _delivery_year_bounds(label):
    """'DY 07/08' or 'DY28/29' -> (June 1 of 20aa, June 1 of 20bb), both UTC midnight."""
    digits = label.removeprefix("DY").strip().split("/")
    start_year = 2000 + int(digits[0])
    end_year = 2000 + int(digits[1])
    return (
        datetime(start_year, 6, 1, tzinfo=UTC),
        datetime(end_year, 6, 1, tzinfo=UTC),
    )


def _format_row(product, start, end, price):
    length_seconds = int((end - start).total_seconds())
    return product, start.strftime("%Y-%m-%dT%H:%M:%SZ"), length_seconds, f"{price:.2f}"


def build(raw, output):
    output.mkdir(parents=True, exist_ok=True)

    verify(raw / RPM_FILE, RPM_SHA256, RPM_FILE)
    capacity_rows = [
        _format_row("Capacity", start, end, price)
        for start, end, price in read_capacity_rto(raw / RPM_FILE)
    ]
    write_csv(output / "pjm-capacity-rto.csv", OUTPUT_COLUMNS, capacity_rows)
    print(f"pjm: {len(capacity_rows)} real capacity delivery years -> pjm-capacity-rto.csv")

    for cache_name, (_, product) in KEYED_FEEDS.items():
        source = raw / f"{cache_name}.csv"
        if not source.exists():
            print(f"pjm: {cache_name} not fetched (no PJM_API_KEY at download time) - skipped")
            continue

        # Raw-feed normalization for the keyed products is intentionally not implemented yet:
        # building it against a schema nobody here has verified against a real response would
        # risk silently getting it wrong. Once a key is available, extend this branch against the
        # feed's actual CSV columns rather than guessing them. See decision 0061.
        raise NotImplementedError(
            f"pjm: {cache_name}.csv was fetched but normalizing it is not implemented - "
            "verify its real column schema before extending build() for it."
        )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("download", "build"))
    parser.add_argument("--raw", type=Path, default=Path("raw/pjm"))
    parser.add_argument("--output", type=Path, default=Path("cache/market"))
    args = parser.parse_args()
    try:
        if args.command == "download":
            download(args.raw)
        else:
            build(args.raw, args.output)
    except (OSError, ValueError) as error:
        parser.exit(1, f"pjm: {error}\n")


if __name__ == "__main__":
    main()
