"""Compare one-second Spokane reference runs with Avista's historical electricity demand."""

import argparse
import csv
from datetime import UTC, datetime
from html import escape
from itertools import groupby
import json
from math import ceil, floor, isfinite
from pathlib import Path
from statistics import StatisticsError, correlation, fmean, median

from eia930 import HOUR, OUTPUT_COLUMNS, WINDOWS
from spokane import write_csv


SIMULATION_COLUMNS = ("utc_start", "simulated_demand_kw", "household_import_kwh")
MIN_CORRELATION = 0.50
MAX_MEDIAN_PEAK_ERROR_HOURS = 4
SEASONAL_RANGE = (0.75, 3.0)
ANNUAL_RATIO_RANGE = (0.50, 1.50)
AVISTA_ANNUAL_KWH = 2_647_569_000 / 235_424
AVISTA_ANNUAL_SOURCE = (
    "https://www.utc.wa.gov/sites/default/files/2022-05/"
    "NEW-AVA-2021-WA-Electric-Annual-Rpt-4-29-2022.pdf#page=19"
)


def read_hours(path, columns, start, hours):
    """Reject reordered, omitted, duplicate and extra hours, even at the edges."""
    with path.open(encoding="utf-8-sig", newline="") as source:
        rows = csv.reader(source)
        if tuple(next(rows, ())) != columns:
            raise ValueError(f"{path.name}: unexpected columns")
        for index, row in enumerate(rows):
            expected = start + index * HOUR
            if (index >= hours or len(row) != len(columns)
                    or row[0] != expected.strftime("%Y-%m-%dT%H:%M:%SZ")):
                raise ValueError(f"{path.name}: unexpected row {index + 2}, expected {expected.isoformat()}")
            values = tuple(float(value) if value else None for value in row[1:])
            if values[0] is None or any(value is not None and not isfinite(value) for value in values):
                raise ValueError(f"{path.name}: invalid value at {expected.isoformat()}")
            if columns == SIMULATION_COLUMNS and (values[1] is None or values[1] < 0):
                raise ValueError(f"{path.name}: invalid household import at {expected.isoformat()}")
            if columns == OUTPUT_COLUMNS and values[0] <= 0:
                raise ValueError(f"{path.name}: invalid adjusted EIA demand at {expected.isoformat()}")
            yield expected, *values
        if rows.line_num != hours + 1:
            raise ValueError(f"{path.name}: expected exactly {hours} hours")


def normalized(values):
    average = fmean(values)
    if average <= 0:
        raise ValueError("Expected positive mean electricity demand")
    return [value / average for value in values]


def peak_errors(instants, simulation, observed, zone):
    aligned = zip((instant.astimezone(zone) for instant in instants), simulation, observed, strict=True)
    for day, rows in groupby(aligned, key=lambda row: row[0].date()):
        samples = list(rows)
        # Python's max keeps the earliest hour of an exact tie.
        simulated_hour = max(samples, key=lambda row: row[1])[0].hour
        avista_hour = max(samples, key=lambda row: row[2])[0].hour
        difference = abs(simulated_hour - avista_hour)
        yield day, simulated_hour, avista_hour, min(difference, 24 - difference)


def compare_window(cache, profiles, output, window):
    label = window.start.strftime("%Y-%m")
    start = window.start.astimezone(UTC)
    count = (window.end.astimezone(UTC) - start) // HOUR
    run = list(read_hours(profiles / f"{label}.csv", SIMULATION_COLUMNS, start, count))
    truth = list(read_hours(cache / f"ava-{label}.csv", OUTPUT_COLUMNS, start, count))
    hours, simulation, imports = zip(*run)
    _, avista, raw, imputed = zip(*truth)
    sim_shape, avista_shape = normalized(simulation), normalized(avista)
    # A flat simulated profile fails the shape gate and still gets a report.
    try:
        pearson = correlation(sim_shape, avista_shape)
    except StatisticsError:
        pearson = None
    days = list(peak_errors(hours, simulation, avista, window.start.tzinfo))
    peak_error = median(row[3] for row in days)
    sim_peak = simulation.index(max(simulation))
    ava_peak = avista.index(max(avista))
    metrics = {
        "hours": count,
        "pearson_r": pearson,
        "median_daily_peak_error_hours": peak_error,
        "days_within_peak_window": sum(row[3] <= MAX_MEDIAN_PEAK_ERROR_HOURS for row in days),
        "days": len(days),
        "eia_imputed_hours": sum(value is not None for value in imputed),
        "simulation_peak_kw": simulation[sim_peak],
        "simulation_peak_local_start": hours[sim_peak].astimezone(window.start.tzinfo).isoformat(),
        "avista_peak_kw": avista[ava_peak],
        "avista_peak_local_start": hours[ava_peak].astimezone(window.start.tzinfo).isoformat(),
        "shape_passed": pearson is not None and pearson >= MIN_CORRELATION,
        "peak_timing_passed": peak_error <= MAX_MEDIAN_PEAK_ERROR_HOURS,
    }
    write_csv(output / f"hourly-{label}.csv",
              ("utc_start", "simulated_demand_kw", "avista_adjusted_kw", "avista_reported_kw",
               "avista_imputed_kw", "simulated_over_mean", "avista_over_mean", "household_import_kwh"),
              zip((hour.strftime("%Y-%m-%dT%H:%M:%SZ") for hour in hours),
                  simulation, avista, raw, imputed, sim_shape, avista_shape, imports, strict=True))
    write_csv(output / f"peaks-{label}.csv",
              ("local_date", "simulation_peak_hour", "avista_peak_hour", "circular_error_hours"), days)
    (output / f"{label}.svg").write_text(
        plot(label, sim_shape, avista_shape, len(days)), encoding="utf-8")
    return metrics


def plot(label, simulation, avista, days):
    width, height = 960, 290
    left, right, top, bottom = 52, width - 14, 16, height - 47
    minimum = min(0.0, min(simulation), min(avista))
    maximum = max(1.0, max(simulation), max(avista))
    step = ceil((maximum - minimum) * 2 / 5) / 2
    first_tick, last_tick = floor(minimum / step), ceil(maximum / step)
    lower, upper = first_tick * step, last_tick * step

    def x(index):
        return left + index * (right - left) / (len(simulation) - 1)

    def y(value):
        return bottom - (value - lower) * (bottom - top) / (upper - lower)

    grid = []
    for tick in range(first_tick, last_tick + 1):
        value = tick * step
        height_px = y(value)
        grid.append(f'<path d="M{left},{height_px:.1f} H{right}" stroke="#ddd"/>'
                    f'<text x="{left - 8}" y="{height_px + 4:.1f}" text-anchor="end">{value:g}</text>')
    grid.append(f'<path d="M{left},{y(1):.1f} H{right}" stroke="#9aa8ae" stroke-dasharray="5 4"/>')
    for day in (1, 5, 10, 15, 20, 25, days):
        grid.append(f'<text x="{x((day - 1) * 24):.1f}" y="{bottom + 20}" text-anchor="middle">{day}</text>')
    lines = []
    for values, color in ((avista, "#4b5965"), (simulation, "#057a75")):
        points = " ".join(f"{x(index):.1f},{y(value):.1f}" for index, value in enumerate(values))
        lines.append(f'<polyline points="{points}" fill="none" stroke="{color}" stroke-width="1.5"/>')
    return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {width} {height}" '
            f'role="img" font-family="system-ui, sans-serif" font-size="12">'
            f'<title>{escape(label)} hourly demand divided by its monthly mean</title>'
            '<desc>Avista is gray and the Spokane simulation is teal.</desc>'
            f'<rect width="{width}" height="{height}" fill="white"/>'
            + "".join(grid + lines)
            + f'<text x="{width // 2}" y="{height - 4}" text-anchor="middle">Local day of month</text></svg>\n')


def write_html(output, metrics):
    rows, figures = [], []
    for label, period in metrics["periods"].items():
        pearson = period["pearson_r"]
        display_r = "undefined" if pearson is None else f"{pearson:.3f}"
        shape = "Pass" if period["shape_passed"] else "Fail"
        peak = "Pass" if period["peak_timing_passed"] else "Fail"
        rows.append(f"<tr><th>{label}</th><td>{period['hours']:,}</td><td>{display_r} ({shape})</td>"
                    f"<td>{period['median_daily_peak_error_hours']:g} h ({peak})</td>"
                    f"<td>{period['days_within_peak_window']} of {period['days']}</td>"
                    f"<td>{period['eia_imputed_hours']}</td></tr>")
        figures.append(f'<h2>{label}</h2><img src="{label}.svg" alt="Hourly demand as a multiple of the '
                       f'monthly mean in {label}"><p><a href="hourly-{label}.csv">Hourly data</a> · '
                       f'<a href="peaks-{label}.csv">Daily peak hours</a></p>')
    result = "Pass" if metrics["passed"] else "Fail"
    seasonal = metrics["seasonal"]
    annual = metrics["annual"]
    annual_result = "Pass" if annual["passed"] else "Fail"
    seasonal_result = "Pass" if seasonal["passed"] else "Fail"
    html = f"""<!doctype html>
<html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Spokane electricity demand validation</title>
<style>
body {{font: 16px system-ui,sans-serif; max-width: 990px; margin: 2rem auto; padding: 0 1rem; color: #243038;}}
table {{border-collapse: collapse; text-align: left;}}
th, td {{padding: .55rem; border-bottom: 1px solid #ccd4d8;}}
img {{width: 100%;}}
</style>
<h1>Spokane electricity demand validation</h1>
<p><strong>{result}</strong> · <a href="metrics.json">Machine-readable results</a></p>
<p>The one-second reference engine uses ResStock donor thermostat profiles and 384 tract-weighted
Spokane homes per month. Each series is divided by its monthly mean. The Avista balancing authority
includes nonresidential demand and serves a wider area. Monthly peaks use the local start of each
hourly interval.</p>
<table><thead><tr><th>Period</th><th>Hours</th><th>Pearson r</th><th>Median peak error</th>
<th>Days within 4 h</th><th>EIA-imputed hours</th></tr></thead><tbody>{''.join(rows)}</tbody></table>
<p>Each period requires Pearson r ≥ {MIN_CORRELATION:.2f} and median daily peak error ≤
{MAX_MEDIAN_PEAK_ERROR_HOURS} hours.</p>
<p><strong>{seasonal_result}.</strong> January/June simulated monthly peak ratio
{seasonal['simulation_ratio']:.3f}, compared with {seasonal['avista_ratio']:.3f} for Avista.
Screening range {SEASONAL_RANGE[0]:g} to {SEASONAL_RANGE[1]:g}.</p>
<p><strong>{annual_result}.</strong> 2021 household imports averaged {annual['kwh_per_home']:,.0f}
kWh/home from 8,760 simulated hours and 192 tract-weighted homes. The
<a href="{AVISTA_ANNUAL_SOURCE}">2021 Washington Avista residential benchmark</a> is
{AVISTA_ANNUAL_KWH:,.0f} kWh/customer. Screening range {annual['range_kwh'][0]:,.0f} to
{annual['range_kwh'][1]:,.0f} kWh/home.</p>
<p><span style="color:#057a75">Spokane simulation</span> · <span style="color:#4b5965">Avista EIA-930</span>.
The chart axes show a multiple of each series' monthly mean (1.00).</p>
{''.join(figures)}
</html>
"""
    (output / "index.html").write_text(html, encoding="utf-8")


def report(cache, profiles, output):
    output.mkdir(parents=True, exist_ok=True)
    periods = {window.start.strftime("%Y-%m"): compare_window(cache, profiles, output, window)
               for window in WINDOWS}
    summer, winter = periods["2021-06"], periods["2024-01"]
    sim_ratio = winter["simulation_peak_kw"] / summer["simulation_peak_kw"]
    ava_ratio = winter["avista_peak_kw"] / summer["avista_peak_kw"]
    annual_range = [ratio * AVISTA_ANNUAL_KWH for ratio in ANNUAL_RATIO_RANGE]
    annual_kwh = sum(row[2] for row in read_hours(profiles / "annual-2021.csv", SIMULATION_COLUMNS,
                                               datetime(2021, 1, 1, tzinfo=UTC), 8760))
    metrics = {
        "periods": periods,
        "thresholds": {"min_pearson_r": MIN_CORRELATION, "max_median_peak_error_hours": MAX_MEDIAN_PEAK_ERROR_HOURS},
        "seasonal": {"simulation_ratio": sim_ratio, "avista_ratio": ava_ratio, "range": SEASONAL_RANGE,
                     "passed": SEASONAL_RANGE[0] <= sim_ratio <= SEASONAL_RANGE[1]},
        "annual": {"kwh_per_home": annual_kwh, "avista_kwh_per_customer": AVISTA_ANNUAL_KWH,
                   "range_kwh": annual_range, "passed": annual_range[0] <= annual_kwh <= annual_range[1]},
    }
    metrics["passed"] = (all(period["shape_passed"] and period["peak_timing_passed"] for period in periods.values())
                         and metrics["seasonal"]["passed"] and metrics["annual"]["passed"])
    (output / "metrics.json").write_text(json.dumps(metrics, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    write_html(output, metrics)
    return metrics["passed"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cache", type=Path)
    parser.add_argument("profiles", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--report-only", action="store_true", help="write results for the xUnit acceptance tests")
    args = parser.parse_args()
    try:
        passed = report(args.cache, args.profiles, args.output)
    except (OSError, ValueError) as error:
        parser.exit(1, f"validation_report: {error}\n")
    if not passed and not args.report_only:
        parser.exit(1, f"Spokane demand validation failed. See {args.output}/metrics.json.\n")


if __name__ == "__main__":
    main()
