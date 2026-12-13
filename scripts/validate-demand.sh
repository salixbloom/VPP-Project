#!/usr/bin/env bash
set -euo pipefail

host_path() {
    if command -v cygpath >/dev/null; then
        cygpath -am "$1"
    else
        realpath "$1"
    fi
}

report=artifacts/validation/report
# Use a fresh profile directory for each run so failed simulations cannot leave stale data.
mkdir -p "$report"
profiles=$(mktemp -d artifacts/validation/profiles.XXXXXXXX)
export VPP_VALIDATION_CACHE VPP_VALIDATION_OUTPUT VPP_VALIDATION_METRICS
VPP_VALIDATION_CACHE=$(host_path data/cache)
VPP_VALIDATION_OUTPUT=$(host_path "$profiles")
VPP_VALIDATION_METRICS="$(host_path "$report")/metrics.json"
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'
image=python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f
data_mount="type=bind,source=$(host_path data),target=/data"
report_mount="type=bind,source=$(host_path "$report"),target=/report"
profile_mount="type=bind,source=$VPP_VALIDATION_OUTPUT,target=/profiles,readonly"
container_user="$(id -u):$(id -g)"
if command -v cygpath >/dev/null; then
    container_user=0:0 # Git Bash IDs do not own Docker Desktop's bind-mounted files.
fi
container=(docker run --rm --user "$container_user" --mount "$data_mount" --workdir /data)
project=tests/Sim.Validation.Tests/Sim.Validation.Tests.csproj
test=(dotnet test --project "$project" --configuration Release --no-build --filter-trait Category=Validation)
dotnet restore "$project" --locked-mode
dotnet build "$project" --configuration Release --no-restore

"${container[@]}" "$image" sh -ec 'python -B eia930.py download && python -B validation_weather.py download'
if [[ ! -f data/raw/validation-weather/nsrdb-kgeg-2020-edge.csv ||
      ! -f data/raw/validation-weather/nsrdb-kgeg-2022-edge.csv ||
      ! -f data/raw/validation-weather/nsrdb-kgeg-2023-edge.csv ||
      ! -f data/raw/validation-weather/nsrdb-kgeg-2024-jan.csv ]]; then
    docker build --file data/Dockerfile.solar --tag spokane-vpp-solar:1 data
    "${container[@]}" spokane-vpp-solar:1 python -B validation_weather.py download-solar
fi
"${container[@]}" --network none "$image" sh -ec '
    python -B -m unittest -v check_eia930 check_validation_report
    python -B eia930.py build
    python -B validation_weather.py build
'

"${test[@]}" --filter-class 'Sim.Validation.Tests.SpokaneDemandValidationTests'
"${container[@]}" --network none --mount "$report_mount" --mount "$profile_mount" "$image" \
    python -B validation_report.py cache/validation /profiles /report --report-only
"${test[@]}" --filter-class 'Sim.Validation.Tests.SpokaneDemandAcceptanceTests'
