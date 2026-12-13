# Spokane source data

Run these commands in PowerShell from the repository root with Docker Desktop's Linux engine
running. Downloads are cached under git-ignored `data/raw/`. The build reads the cache with
container networking disabled and writes the five cleaned tables under git-ignored
`data/cache/spokane/`. The Python image, input files and solar archive are pinned.

```powershell
$data = (Resolve-Path -LiteralPath data).Path
$image = 'python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f'

docker run --rm --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B spokane.py download
docker build --file data/Dockerfile.solar --tag spokane-vpp-solar:1 data
docker run --rm --mount "type=bind,source=$data,target=/data" --workdir /data spokane-vpp-solar:1 python -B spokane.py download-solar
docker run --rm --network none --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B spokane.py build
docker run --rm --network none --mount "type=bind,source=$data,target=/data,readonly" --workdir /data $image python -B check_pipeline.py -v
```

| Output | Source and interpretation |
| --- | --- |
| `tract-housing.csv` | 2020–2024 ACS tables B25032, B25036 and B25040. One row per tract, dimension and category. City estimates preserve whole-tract counts and reconcile split tracts to the published total for Spokane city. |
| `tract-pumas.csv` | Census 2020-to-2010 tract and 2010 tract-to-PUMA relationship files. Positive land intersections supply the numerator and denominator for each tract-to-PUMA weight. |
| `resstock-candidates.csv` | Spokane County entries from ResStock 2024.2 baseline, AMY 2018. Building ID, 2010 PUMA, sample weight, housing type, vintage, primary heat fuel, tenure, HVAC class and peak seasonal electric demand. Blank tenure records were published as `Not Available`. |
| `kgeg-temperature.csv` | NOAA Global Hourly station `72785024157` (KGEG), 2021. Valid temperature reports in degrees Celsius at their original UTC observation times. |
| `kgeg-irradiance.csv` | NSRDB GOES CONUS v4.0.0, 2021. Hourly mean global horizontal irradiance in W/m² from 12 five-minute readings per hour. |

ACS estimates describe occupied housing. To estimate the part of a split tract inside Spokane
(place FIPS `5367000`), the pipeline uses the share of 2020 Census block housing units inside the
city. It apportions the remainder of the published city household total across the split tracts
by these weights and deterministically rounds each margin to its tract's city count. The 2020
boundary and housing distribution approximate the 2020–2024 survey period. The ACS tables keep
structure, vintage, fuel and tenure as separate marginal distributions.

The NOAA series retains the source timestamps. It excludes missing and suspect temperatures and
uses the routine METAR when another report has the same timestamp. Phase 1.8 owns interpolation.

For NSRDB, the pinned archive's nearest grid cell to Spokane International Airport (47.6216° N,
117.528° W) is zero-based row `239439` (47.62000° N, 117.53000° W). Selection used latitude and
longitude scaled by the cosine of the airport's latitude. The extractor reads that cell's data
with HTTP byte ranges, so it needs neither API credentials nor a local copy of the 2.11 TB archive.

## Generate and verify the Spokane city

After building the source tables, run the pinned .NET SDK on the host. The output directory
is published only after the binary city has been read back and its topology and ACS margins
have passed validation. Running the same command again checks the existing files. Use a fresh
output directory for a different seed or different adoption settings.

```powershell
dotnet run --project src/Sim.CityBuilder -c Release -- --spokane data/cache/spokane --out data/cache/spokane-city --seed 1
dotnet run --project src/Sim.CityBuilder -c Release -- --verify-spokane data/cache/spokane --out data/cache/spokane-city --seed 1
```

The package contains `spokane.city`, `homes.csv`, and `grid.csv`. `spokane.city` uses the
version 3 city format and includes deterministic household schedules with equal default weights
for the four synthetic profiles. The ACS and ResStock calibration supplies the housing stock.
Generate into a fresh directory when upgrading a version 2 package.
`homes.csv` joins its home IDs to the ACS tract, ResStock building
and 2010 PUMA. It also records the detailed calibrated categories, donor proxy flags,
simulation archetype index and design demand. `grid.csv` records one-based IDs, child ranges,
design demand and planning ratings for transformers, circuits and substations. Power
values in both records are in kW. The verify command reproduces all three files and runs one
cold step against the saved binary in the reference engine.

Within each tract, the sampler uses the PUMA land-overlap shares and normalizes the published
ResStock sample weights within each PUMA. Every occupied household consumes one remaining ACS
quota in each dimension. First select a heating-fuel quota, then draw a weighted donor with
the best support for the remaining fuel, structure, vintage and tenure quotas, in that
priority order. For detailed categories within a comparable ResStock band, the remaining
ACS quota determines the assignment probability. Among equally compatible donors, the
remaining ACS demand relative to the local stock share increases the weight for
underrepresented categories. Tenure gets the full adjustment. Structure and vintage use its
square root to temper adjustments across correlated categories. The assigned household data
retains the detailed ACS margins. The independent audit checks every donor proxy flag and
reports the largest tract-level donor gap in each comparable margin.

Sources have different vintages and levels of detail. A proxy flag records a donor outside
the comparable category, unknown donor tenure, or the use of an earlier donor for a home
built in 2020 or later. The four existing thermal archetypes approximate the assigned equipment
mix. Electric homes use resistance unless their electric donor has a heat pump, and older
and newer heat-pump homes use the two heat-pump archetypes. The gas archetype represents
non-electric heating, and ACS homes with no heat receive no HVAC device. Households assigned heat pumps
are eligible for enrollment. Other device adoption uses the configured synthetic rates.

For seed 1, the revised weighting reduced the number of structure proxy assignments from
606 to 348 and vintage proxies from 3,006 to 2,061. Tenure proxy assignments increased
from 2,397 to 2,462, while the largest tract-level tenure gap fell from 13.44 to 12.37
percentage points. The largest comparable vintage gap was 11.74 percentage points.
All 437 fuel substitutions are bottled-gas households with no propane donor in their
eligible PUMAs. The audit measures donor gaps as half the sum of absolute category-share
differences in a tract.

Design demand takes the greater of the donor's seasonal electric peak and the engine's
peak appliance load plus HVAC design draw, then adds adopted battery, EV and water-heater
charge limits. HVAC uses a cold recovery case at compressor lockout and a 45 °C cooling case.
Contiguous groups are sized bottom-up to 80% of synthetic ratings, with coincident peaks and
zero solar credit. These ratings represent a planning scenario. Phase 1.9 owns runtime grid
loading and constraints.

The [nightly workflow](../.github/workflows/nightly.yml) caches the pinned inputs, rebuilds
two identical packages, and audits the exported household and grid records against the source
data with `scripts/validate-spokane.sh`.

## Sources

- [2024 ACS table-based summary file](https://www.census.gov/programs-surveys/acs/data/summary-file.2024.html)
- [2020 PL 94-171 Washington archive](https://www2.census.gov/programs-surveys/decennial/2020/data/01-Redistricting_File--PL_94-171/Washington/)
- [Spokane city household count](https://www.census.gov/quickfacts/fact/table/spokanecitywashington/POP010220)
- [Census 2020 tract relationships](https://www.census.gov/geographies/reference-files/2020/geo/relationship-files.html)
- [Census 2010 tract-to-PUMA file](https://www2.census.gov/geo/docs/maps-data/data/rel/2010_Census_Tract_to_2010_PUMA.txt)
- [ResStock release catalog](https://resstock.nlr.gov/datasets)
- [NOAA Integrated Surface Database](https://www.ncei.noaa.gov/products/land-based-station/integrated-surface-database)
- [NSRDB public data archive](https://registry.opendata.aws/nrel-pds-nsrdb/)
