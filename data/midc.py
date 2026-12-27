"""Build the real Mid-Columbia (Mid-C) daily on-peak price series for PLAN-phase2.md 3.8.

EIA's wholesale electricity markets page republishes ICE's daily price index data, including
Mid-C Peak, as a plain annual spreadsheet - genuinely public, no API key, no account.
"""

import argparse
import datetime
from pathlib import Path

from spokane import download as _download_pinned
from spokane import verify, write_csv
from xlsx import sheet_rows

ARCHIVE_FILE = "ice_electric-2025final.xlsx"
ARCHIVE_URL = f"https://www.eia.gov/electricity/wholesale/xls/archive/{ARCHIVE_FILE}"
ARCHIVE_SHA256 = "5890d90e227ddff14e2beadf231a7a5792c6328f697466f4e2383982a600780b"

PRICE_HUB = "Mid C Peak"
EXCEL_EPOCH = datetime.date(1899, 12, 30)  # Excel's 1900 date system, as libreoffice/Excel write it

OUTPUT_COLUMNS = ("date", "price_usd_per_mwh")


def download(raw):
    _download_pinned(raw, sources=((ARCHIVE_FILE, ARCHIVE_URL, ARCHIVE_SHA256),))


def read_midc_peak(archive_path):
    """Yields (trade_date, weighted_average_price_usd_per_mwh) for every Mid C Peak row."""
    for cells in sheet_rows(archive_path):
        if cells.get("A") != PRICE_HUB:
            continue

        trade_date_serial = cells.get("B")
        weighted_avg = cells.get("G")
        if trade_date_serial is None or weighted_avg is None:
            continue

        trade_date = EXCEL_EPOCH + datetime.timedelta(days=int(float(trade_date_serial)))
        yield trade_date, float(weighted_avg)


def build(raw, output):
    output.mkdir(parents=True, exist_ok=True)

    verify(raw / ARCHIVE_FILE, ARCHIVE_SHA256, ARCHIVE_FILE)
    rows = sorted(
        (date.isoformat(), f"{price:.2f}")
        for date, price in read_midc_peak(raw / ARCHIVE_FILE)
    )

    if not rows:
        raise ValueError(f"No '{PRICE_HUB}' rows found in {ARCHIVE_FILE}")

    write_csv(output / "midc-daily-onpeak.csv", OUTPUT_COLUMNS, rows)
    print(f"midc: {len(rows)} real {PRICE_HUB} trading days -> midc-daily-onpeak.csv "
          f"({rows[0][0]} to {rows[-1][0]})")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("download", "build"))
    parser.add_argument("--raw", type=Path, default=Path("raw/midc"))
    parser.add_argument("--output", type=Path, default=Path("cache/market"))
    args = parser.parse_args()
    try:
        if args.command == "download":
            download(args.raw)
        else:
            build(args.raw, args.output)
    except (OSError, ValueError) as error:
        parser.exit(1, f"midc: {error}\n")


if __name__ == "__main__":
    main()
