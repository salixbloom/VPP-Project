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

## Residential positions

`src/Sim.CityBuilder/Data/spokane-homes.bin` holds 83,384 residential positions around Spokane, each
rounded to 10 m, as pairs of 16-bit east and south cell numbers. They come from the
[Washington State Current Parcels](https://services.arcgis.com/jsIt88o09Q0r1j8h/ArcGIS/rest/services/Current_Parcels/FeatureServer)
layer, retrieved 2026-12-24. The state offers it as open data for any purpose. The county's own copy is
CC BY-NC-SA and is not used. The script requests only land-use codes and center points: no addresses,
owners or parcel numbers.

```powershell
docker run --rm --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B parcels.py download
docker run --rm --network none --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B parcels.py build
```

The build writes `data/cache/spokane-homes.bin`. The state replaces its layer over time, so a new
download will not match the pinned digest. Updating the digest and the committed file moves homes in every
city that uses them.

## Terrain and plot borders

`src/Dashboard/wwwroot/ground/` holds the ground drawn under those homes (decision 0094): a picture of heights and
water from the USGS [3D Elevation Program](https://elevation.nationalmap.gov/arcgis/rest/services/3DEPElevation/ImageServer)
and [National Hydrography Dataset](https://hydro.nationalmap.gov/arcgis/rest/services/nhd/MapServer), and plot
outlines from the state layer above, retrieved 2026-12-26. Only shapes are requested.

```powershell
docker run --rm --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B terrain.py download
docker run --rm --network none --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B terrain.py build
```

The build writes `spokane-terrain.png` and `spokane-lots.bin` to `data/cache`. As with the homes, a new download
will not match the pinned digests.

## Generate and verify the Spokane city

After building the source tables, run the pinned .NET SDK on the host. The output directory
is published only after the binary city has been read back and its topology and ACS margins
have passed validation. Running the same command again checks the existing files. Use a fresh
output directory for a different seed or different adoption settings.

```powershell
dotnet run --project src/Sim.CityBuilder -c Release -- --spokane data/cache/spokane --out data/cache/spokane-city --seed 1
dotnet run --project src/Sim.CityBuilder -c Release -- --verify-spokane data/cache/spokane --out data/cache/spokane-city --seed 1
```

The package contains `spokane.city`, `homes.csv`, and `grid.csv`. `spokane.city` now uses
version 4 with hourly thermostat profiles from the assigned ResStock donors. Occupancy
schedules retain their four deterministic profiles. The ACS and ResStock calibration
supplies the housing stock. Generate into a fresh directory when upgrading an older package.
Version 3 cities still load with their built-in archetype thermostat schedules.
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

## EIA-930 demand for model validation

Phase 1.13 starts with the Avista balancing authority (AVA) series for June 2021 and
January 2024. The first command downloads the two checksum-pinned EIA balance files.
The offline build writes 720 and 744 hourly records under the ignored data cache.

~~~powershell
$data = (Resolve-Path -LiteralPath data).Path
$image = 'python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f'
$mount = "type=bind,source=$data,target=/data"
docker run --rm --mount $mount --workdir /data $image python -B eia930.py download
docker run --rm --network none --mount $mount --workdir /data $image python -B eia930.py build
docker run --rm --network none --mount "$mount,readonly" --workdir /data $image python -B -m unittest -v check_eia930
~~~

The output files are data/cache/validation/ava-2021-06.csv and
data/cache/validation/ava-2024-01.csv. Each row represents an hourly average, in
kW, starting at utc_start. The source uses hour-ending labels. The builder
subtracts one hour to align each value with the simulator's interval start,
checks EIA's Pacific time labels, and rejects missing or duplicate hours.

The load-shape comparison uses `demand_kw`, EIA's adjusted demand series.
The builder also preserves reported_demand_kw and imputed_demand_kw. June required
zero imputations. January had seven EIA-imputed hours on January 5, including a
reported reading of −58,286,000 kW. The builder applies EIA's supplied values without
additional substitutions. The [EIA-930 methodology and data-quality notes](https://www.eia.gov/electricity/930-content/about.html)
and the published [2021 balance CSV](https://www.eia.gov/electricity/gridmonitor/sixMonthFiles/EIA930_BALANCE_2021_Jan_Jun.csv)
and [2024 balance CSV](https://www.eia.gov/electricity/gridmonitor/sixMonthFiles/EIA930_BALANCE_2024_Jan_Jun.csv)
document and supply the source data.

## Spokane demand validation

After a Release build of the solution, run these commands from the repository root in Bash.
Both use Docker for the pinned source data and host .NET for the simulator.

~~~bash
bash scripts/validate-spokane.sh
bash scripts/validate-demand.sh
~~~

The second command verifies the Avista and weather inputs, runs the dedicated
`Sim.Validation.Tests` project, and writes the plotted report to
`artifacts/validation/report/index.html`. The report includes machine-readable metrics,
the complete matched hourly CSVs, and each day's local peak hours. The nightly workflow
uploads the report on either outcome. The acceptance tests exit nonzero when a threshold
fails. The validation project runs explicitly after source preparation and sits outside
the regular solution build, coverage and mutation suites.

The simulator runs the reference engine at one-second resolution with a 72-hour weather
warm-up and no dispatch. It uses a seeded sample of the seed-1 Spokane city, with 384
homes for each month and 192 for the annual run. Each of 71 tracts contributes at least
one household and receives its full city population weight. Homes keep their city IDs,
equipment, thermal archetypes and occupancy schedules. Each home uses its assigned ResStock
donor thermostat profile. The report compares weighted residential net draw with the wider
mixed-sector Avista balancing area. Each monthly
series is divided by its own mean. Per-home annual electricity is the integral of
positive net import at each meter, using all 8,760 UTC hours in 2021 and a fixed Spokane
standard-time schedule. The monthly runs use the Spokane offset in effect in each month.

The weather inputs use observed KGEG temperatures and actual NSRDB hourly mean irradiance,
including the warm-up and interpolation edges. January 2024 uses 2024 weather.
June 2021 and the annual run use 2021 weather. The additional NOAA files and NSRDB
hourly slices have verified digests in `validation_weather.py`.

| Check | Nightly criterion | Shared thermostat baseline | ResStock donor thermostats |
| --- | --- | --- | --- |
| June 2021 hourly shape | Pearson r ≥ 0.50 across 720 matched hours | 0.313, fail | 0.516, pass |
| January 2024 hourly shape | Pearson r ≥ 0.50 across 744 matched hours | 0.640, pass | 0.906, pass |
| Daily peak time | Median circular local-hour error ≤ 4 h in each month | June 2 h (22/30 days within 4 h), January 0 h (21/31), pass | June 2 h (24/30), January 1 h (26/31), pass |
| Peak demand ratio | January ÷ June simulated monthly maximum in [0.75, 3.00] | 1.162, pass | 1.719, pass. Avista measured 1.058. |
| Annual household import | 5,623–16,869 kWh/home | 15,247 kWh/home, pass | 16,768 kWh/home, pass. The result is 101 kWh below the upper limit. |

Daily peak comparisons use the local start of an hourly interval. Exact ties select
the earliest hour. The screens were fixed before scoring. A 0.50 correlation requires
a positive hourly association while accounting for the difference in customer mix.
The four-hour window checks the time of day. The broad seasonal range screens for
implausible winter/summer contrasts. The annual range is 50%–150% of the approximately
11,246 kWh/customer reported by the utility for Washington in 2021. It uses 2,647,569 MWh
of residential sales divided by 235,424 average monthly residential customers.
[Avista's Washington State Electric Annual Report](https://www.utc.wa.gov/sites/default/files/2022-05/NEW-AVA-2021-WA-Electric-Annual-Rpt-4-29-2022.pdf#page=19)

The simulated June peak was June 6 at 17:00 PDT. KGEG reached just 12.8 °C that day.
Avista peaked during the heat dome on June 29 at 16:00 PDT, when KGEG reached 42.2 °C.
A separate one-second replay attributed 443,076 kW of June 6's 554,128 kW
simulated peak to space heating. The peak begins when all archetypes switch
to their shared 17:00 comfort setpoint. Space heating contributed zero at Avista's
June 29 peak hour. These observations identify synchronized heating recovery
as the reason to replace the shared schedule. The pinned ResStock baseline contains 379
of 856 unweighted Spokane County donor records with no heating setpoint offset. Only 22
donors specify an offset during any daytime period. After applying donor schedules,
space heating in the original peak hour fell to 72,593 kW. The revised June peak
occurred on June 29 at 18:00 PDT, two hours after Avista's heat-dome peak.
See [0050](../docs/decisions/0050-spokane-thermostat-profiles.md) for schedule and clock details.

## PJM market prices (Phase 3.1)

Capacity auction clearing prices are genuinely public - PJM posts the RPM Base Residual Auction
summary spreadsheet with no API key. Day-ahead hourly energy, real-time energy, and reserve
clearing prices are not: they live behind PJM's Data Miner 2 API, which rejects anonymous calls
and needs a free account's subscription key. `download` fetches capacity unconditionally; it
fetches the other three only when `PJM_API_KEY` is set in the environment, and prints why it
skipped them otherwise.

```powershell
$data = (Resolve-Path -LiteralPath data).Path
$image = 'python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f'

docker run --rm --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B pjm.py download
docker run --rm --network none --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B pjm.py build
```

| Output | Source and interpretation |
| --- | --- |
| `pjm-capacity-rto.csv` | PJM's [RPM auction clearing price summary](https://www.pjm.com/markets-and-operations/rpm.aspx) (`rpm-auctions-resource-clearing-price-summary.xlsx`, SHA-256 `a3085c23f498b3fa7ed3909d254e14ac3353dc616249efdef7546faba1e05e12`, fetched 2026-12-19). The first Base Residual Auction row's RTO-zone price for each of the 22 delivery years DY 07/08 through DY 28/29, one row per year, June 1 to the next June 1, in PLAN-phase2.md 3.1's normalized `product,interval_start_utc,interval_length_seconds,price_usd` format. $/MW-day. |

Day-ahead energy, real-time energy, and reserves have no real data yet and no raw-file parser:
`build` raises `NotImplementedError` if it ever finds a keyed-feed cache file, rather than
normalizing against a column schema nobody here has verified against a real response. See
decision [0061](../docs/decisions/0061-market-price-engine.md) for the full reasoning, and
`tests/Vpp.Market.Tests/GoldenFiles/pjm-capacity-rto.csv` for the committed copy the Docker-free
test suite parses without running this pipeline.

## Avista retail rate (Phase 3.6)

EIA-861 ("Sales to Ultimate Customers") is genuinely public - no API key, no account. Same
`download`/`build` convention as `pjm.py`.

```powershell
$data = (Resolve-Path -LiteralPath data).Path
$image = 'python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f'

docker run --rm --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B eia861.py download
docker run --rm --network none --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B eia861.py build
```

| Output | Source and interpretation |
| --- | --- |
| `avista-wa-residential-retail-rate.csv` | EIA's [annual EIA-861 archive](https://www.eia.gov/electricity/data/eia861/) (`f8612025.zip`, SHA-256 `f59f6c732bf685fe0a1591b32227f5ce572dc0dfd26bb5caaeed128ac4e3a396`, fetched 2026-12-20), `Sales_Ult_Cust_2025.xlsx` within it. Avista Corp's Washington, Bundled-service, residential row: $384,862,100 revenue over 2,718,096,000 kWh sold in 2025 = $0.141593/kWh. Used by `Vpp.Settlement.NetMeteringRule.RetailCreditUsd` (decision 0066) as the real rate a net-metered device's existing retail credit is worth. |

## Mid-Columbia daily on-peak price (Phase 3.8)

EIA's wholesale electricity markets page republishes ICE's daily price index data, including
Mid-C Peak, as a plain annual spreadsheet - genuinely public, no key, no account.

```powershell
$data = (Resolve-Path -LiteralPath data).Path
$image = 'python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f'

docker run --rm --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B midc.py download
docker run --rm --network none --mount "type=bind,source=$data,target=/data" --workdir /data $image python -B midc.py build
```

| Output | Source and interpretation |
| --- | --- |
| `midc-daily-onpeak.csv` | EIA's [wholesale electricity markets page](https://www.eia.gov/electricity/wholesale/) (`ice_electric-2025final.xlsx`, SHA-256 `5890d90e227ddff14e2beadf231a7a5792c6328f697466f4e2383982a600780b`, fetched 2026-12-20). Every "Mid C Peak" row's weighted-average price: 229 real trading days, 2024-12-26 through 2025-12-23 (ICE's own trading calendar has gaps - weekends, holidays - which is why it is 229 days, not a full year). Used by `Vpp.Market.NorthwestAnchoredPrices.Scale` (decision 0067) as the real daily on-peak anchor; the PJM shape it scales remains synthetic until a Data Miner 2 key exists (decision 0061). |

## Sources

- [2024 ACS table-based summary file](https://www.census.gov/programs-surveys/acs/data/summary-file.2024.html)
- [2020 PL 94-171 Washington archive](https://www2.census.gov/programs-surveys/decennial/2020/data/01-Redistricting_File--PL_94-171/Washington/)
- [Spokane city household count](https://www.census.gov/quickfacts/fact/table/spokanecitywashington/POP010220)
- [Census 2020 tract relationships](https://www.census.gov/geographies/reference-files/2020/geo/relationship-files.html)
- [Census 2010 tract-to-PUMA file](https://www2.census.gov/geo/docs/maps-data/data/rel/2010_Census_Tract_to_2010_PUMA.txt)
- [ResStock release catalog](https://resstock.nlr.gov/datasets)
- [NOAA Integrated Surface Database](https://www.ncei.noaa.gov/products/land-based-station/integrated-surface-database)
- [NSRDB public data archive](https://registry.opendata.aws/nrel-pds-nsrdb/)
- [PJM RPM capacity market](https://www.pjm.com/markets-and-operations/rpm.aspx)
- [EIA-861 annual data archive](https://www.eia.gov/electricity/data/eia861/)
- [EIA wholesale electricity markets page](https://www.eia.gov/electricity/wholesale/)
