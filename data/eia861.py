"""Build the real Avista WA residential retail rate for PLAN-phase2.md 3.6's net-metering credit.

EIA-861 ("Sales to Ultimate Customers") is genuinely public - no API key, no account. `download`
fetches the pinned annual archive; `build` extracts Avista Corp's Washington, Bundled-service,
residential row and computes revenue / sales as the retail rate in $/kWh.
"""

import argparse
import io
import zipfile
from pathlib import Path
from xml.etree import ElementTree

from spokane import download as _download_pinned
from spokane import verify, write_csv

ARCHIVE_FILE = "f8612025.zip"
ARCHIVE_URL = f"https://www.eia.gov/electricity/data/eia861/zip/{ARCHIVE_FILE}"
ARCHIVE_SHA256 = "f59f6c732bf685fe0a1591b32227f5ce572dc0dfd26bb5caaeed128ac4e3a396"
SALES_ENTRY = "Sales_Ult_Cust_2025.xlsx"

UTILITY = "Avista Corp"
STATE = "WA"
SERVICE_TYPE = "Bundled"

OUTPUT_COLUMNS = ("year", "utility", "state", "rate_usd_per_kwh")

XLSX_NS = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"


def download(raw):
    raw.mkdir(parents=True, exist_ok=True)
    _download_pinned(raw, sources=((ARCHIVE_FILE, ARCHIVE_URL, ARCHIVE_SHA256),))


def _shared_strings(xlsx_bytes):
    with zipfile.ZipFile(io.BytesIO(xlsx_bytes)) as package:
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


def read_avista_wa_residential_rate(archive_path):
    """Yields (year, revenue_thousand_usd, sales_mwh) for each matching row."""
    with zipfile.ZipFile(archive_path) as outer:
        xlsx_bytes = outer.read(SALES_ENTRY)

    strings, sheet = _shared_strings(xlsx_bytes)
    for row in sheet.find(f"{XLSX_NS}sheetData").findall(f"{XLSX_NS}row"):
        cells = {}
        for cell in row.findall(f"{XLSX_NS}c"):
            cells[_column_letters(cell.get("r"))] = _cell_value(cell, strings)

        if (cells.get("C") == UTILITY and cells.get("G") == STATE
                and cells.get("E") == SERVICE_TYPE):
            year = cells.get("A")
            revenue = cells.get("J")
            sales = cells.get("K")
            if year and revenue and sales:
                yield int(float(year)), float(revenue), float(sales)


def build(raw, output):
    output.mkdir(parents=True, exist_ok=True)

    verify(raw / ARCHIVE_FILE, ARCHIVE_SHA256, ARCHIVE_FILE)
    rows = []
    for year, revenue_thousand_usd, sales_mwh in read_avista_wa_residential_rate(raw / ARCHIVE_FILE):
        rate = (revenue_thousand_usd * 1000) / (sales_mwh * 1000)
        rows.append((year, UTILITY, STATE, f"{rate:.6f}"))

    if not rows:
        raise ValueError(f"No {UTILITY}/{STATE}/{SERVICE_TYPE} residential row found in {SALES_ENTRY}")

    write_csv(output / "avista-wa-residential-retail-rate.csv", OUTPUT_COLUMNS, rows)
    for year, _, _, rate in rows:
        print(f"eia861: {year} {UTILITY} {STATE} residential rate = ${rate}/kWh")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("download", "build"))
    parser.add_argument("--raw", type=Path, default=Path("raw/eia861"))
    parser.add_argument("--output", type=Path, default=Path("cache/market"))
    args = parser.parse_args()
    try:
        if args.command == "download":
            download(args.raw)
        else:
            build(args.raw, args.output)
    except (OSError, ValueError) as error:
        parser.exit(1, f"eia861: {error}\n")


if __name__ == "__main__":
    main()
