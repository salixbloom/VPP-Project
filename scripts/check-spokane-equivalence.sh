#!/usr/bin/env bash
set -euo pipefail

host_path() {
    if command -v cygpath >/dev/null; then
        cygpath -am "$1"
    else
        realpath "$1"
    fi
}

output=artifacts/event-driven/full-city
mkdir -p "$output"
export VPP_VALIDATION_CACHE VPP_EQUIVALENCE_OUTPUT
: "${VPP_VALIDATION_CACHE:=$(host_path data/cache)}"
VPP_EQUIVALENCE_OUTPUT=$(host_path "$output")

project=tests/Sim.Validation.Tests/Sim.Validation.Tests.csproj
dotnet restore "$project" --locked-mode
dotnet test --project "$project" --configuration Release --no-restore \
    --filter-trait Category=Equivalence --filter-class Sim.Validation.Tests.SpokaneEquivalenceTests
