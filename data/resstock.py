"""Read Spokane County's Washington ResStock baseline candidates."""

import csv
from decimal import Decimal, InvalidOperation


def build_candidates(path):
    candidates = {}
    fields = (
        "bldg_id", "in.county", "in.puma", "weight", "in.geometry_building_type_recs",
        "in.vintage_acs", "in.heating_fuel", "in.tenure", "in.hvac_heating_type",
        "out.electricity.summer.peak.kw", "out.electricity.winter.peak.kw",
    )
    with path.open(encoding="utf-8", newline="") as source:
        rows = csv.DictReader(source)
        if not set(fields).issubset(rows.fieldnames or ()):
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
                max(seasonal_peaks),
            )
    if not candidates:
        raise ValueError("ResStock: no Spokane County baseline candidates")
    return [candidates[number] for number in sorted(candidates)]
