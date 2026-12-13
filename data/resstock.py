"""Read Spokane County's Washington ResStock baseline candidates."""

import csv
import re
from decimal import Decimal, InvalidOperation


THERMOSTAT_FIELDS = tuple(
    f"in.{mode}_setpoint{suffix}"
    for mode in ("heating", "cooling")
    for suffix in ("", "_has_offset", "_offset_magnitude", "_offset_period")
)
HOURS_PER_DAY = 24


def setpoint_f(label, minimum, maximum):
    if not label.endswith("F") or not label[:-1].isdigit() or not minimum <= int(label[:-1]) <= maximum:
        raise ValueError(f"ResStock: invalid setpoint or offset magnitude {label!r}")
    return int(label[:-1])


def offset(row, mode):
    prefix = f"in.{mode}_setpoint"
    flag, label, period = (row[prefix + suffix] for suffix in
                           ("_has_offset", "_offset_magnitude", "_offset_period"))
    magnitude = setpoint_f(label, 0, 12)
    patterns = {"None": (0, 0)}
    if mode == "heating":
        patterns.update({"Day": (-1, 0), "Night": (0, -1), "Day and Night": (-1, -1)})
    else:
        patterns.update({"Day Setup": (1, 0), "Night Setup": (0, 1), "Night Setback": (0, -1),
                         "Day and Night Setup": (1, 1), "Day Setup and Night Setback": (1, -1)})
    match = re.fullmatch(r"(.+?)(?: ([+-][1-5])h)?", period)
    if not match or match[1] not in patterns:
        raise ValueError(f"ResStock: invalid {mode} offset period {period!r}")
    name, shift = match.groups()
    if ((flag, name == "None", magnitude == 0) not in
            (("No", True, True), ("Yes", False, False))):
        raise ValueError(f"ResStock: inconsistent {mode} offset {flag!r}, {label!r}, {period!r}")
    daytime, nighttime = patterns[name]
    return magnitude * daytime, magnitude * nighttime, int(shift or 0)


def thermostat_hours(row):
    """Return weekday and weekend setpoint pairs, in Celsius at each local hour."""
    bases = (setpoint_f(row["in.heating_setpoint"], 55, 80),
             setpoint_f(row["in.cooling_setpoint"], 60, 95))
    offsets = (offset(row, "heating"), offset(row, "cooling"))
    profiles = []
    for weekend in (False, True):
        values = []
        for hour in range(HOURS_PER_DAY):
            temperatures = []
            for base, (day, night, shift) in zip(bases, offsets, strict=True):
                shifted_hour = (hour - shift) % HOURS_PER_DAY
                # ResStock technical reference, tables 103 and 109. Daytime offsets
                # are weekdays only. Night offsets continue through local midnight.
                delta = night if shifted_hour >= 22 or shifted_hour < 7 else 0
                if not weekend and 9 <= shifted_hour < 17:
                    delta = day
                temperatures.append(Decimal(base + delta - 32) * 5 / 9)
            heat, cool = temperatures
            # Preserve the midpoint of crossed/close setpoints while leaving room for
            # the engine's 1 °C hysteresis band.
            if cool - heat < Decimal("1.1"):
                midpoint = (heat + cool) / 2
                heat, cool = midpoint - Decimal("0.55"), midpoint + Decimal("0.55")
            values.extend((f"{heat:.3f}", f"{cool:.3f}"))
        profiles.append("|".join(values))
    return tuple(profiles)


def build_candidates(path):
    candidates = {}
    fields = (
        "bldg_id", "in.county", "in.puma", "weight", "in.geometry_building_type_recs",
        "in.vintage_acs", "in.heating_fuel", "in.tenure", "in.hvac_heating_type",
        "out.electricity.summer.peak.kw", "out.electricity.winter.peak.kw",
    )
    with path.open(encoding="utf-8", newline="") as source:
        rows = csv.DictReader(source)
        if not set(fields + THERMOSTAT_FIELDS).issubset(rows.fieldnames or ()):
            raise ValueError("ResStock: missing baseline metadata columns")
        for row in rows:
            if row["in.county"] != "G5300630":
                continue
            identity, _, puma, weight, structure, vintage, fuel, tenure, hvac, summer, winter = (
                row[field] for field in fields
            )
            # NHGIS GISJOIN uses two padding digits in the 2010 PUMA identifier.
            if len(puma) != 9 or not puma.startswith("G530") or not puma[4:].isdigit():
                raise ValueError(f"ResStock building {identity}: invalid Washington PUMA {puma}")
            number = int(identity)
            try:
                units = Decimal(weight or "NaN")
                seasonal_peaks = [Decimal(summer or "NaN"), Decimal(winter or "NaN")]
            except InvalidOperation:
                raise ValueError(f"ResStock building {identity}: invalid weight or peak demand") from None
            if (number <= 0 or number in candidates or not units.is_finite() or units <= 0
                    or not all((structure, vintage, fuel, tenure, hvac))):
                raise ValueError(f"ResStock building {identity}: missing or invalid metadata")
            if any(not peak.is_finite() or peak < 0 for peak in seasonal_peaks):
                raise ValueError(f"ResStock building {identity}: invalid seasonal electric peaks")
            candidates[number] = (
                number, "53" + puma[4:], units, structure, vintage, fuel,
                "" if tenure == "Not Available" else tenure,
                "heat-pump" if hvac in ("Ducted Heat Pump", "Non-Ducted Heat Pump") else "other",
                max(seasonal_peaks), *thermostat_hours(row),
            )
    if not candidates:
        raise ValueError("ResStock: no Spokane County baseline candidates")
    return [candidates[number] for number in sorted(candidates)]
