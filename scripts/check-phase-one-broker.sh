#!/usr/bin/env bash
set -euo pipefail

host_path() {
    if command -v cygpath >/dev/null; then
        cygpath -am "$1"
    else
        realpath "$1"
    fi
}

case "${1:-}" in
    week) method=Reference_Spokane_heat_dome_week ;;
    smoke) method=Reference_Spokane_broker_smoke ;;
    million) method=Event_engine_million_homes_through_a_meter_interval ;;
    *) echo "Usage: bash scripts/check-phase-one-broker.sh <week|smoke|million>" >&2; exit 2 ;;
esac

output=artifacts/phase-1-acceptance
mkdir -p "$output"
export VPP_VALIDATION_CACHE VPP_ACCEPTANCE_OUTPUT
: "${VPP_ACCEPTANCE_OUTPUT:=$(host_path "$output")}"
if [[ "$1" != million ]]; then
    : "${VPP_VALIDATION_CACHE:=$(host_path data/cache)}"
fi

project=tests/Sim.Validation.Tests/Sim.Validation.Tests.csproj
dotnet restore "$project" --locked-mode
dotnet test --project "$project" --configuration Release --no-restore --filter-method "*$method*"
