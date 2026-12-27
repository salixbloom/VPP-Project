#!/usr/bin/env bash
set -euo pipefail

source "$(dirname -- "${BASH_SOURCE[0]}")/host-path.sh"

output=artifacts/event-driven/full-city
mkdir -p "$output"
export VPP_VALIDATION_CACHE VPP_EQUIVALENCE_OUTPUT
: "${VPP_VALIDATION_CACHE:=$(host_path data/cache)}"
VPP_EQUIVALENCE_OUTPUT=$(host_path "$output")

project=tests/Sim.Validation.Tests/Sim.Validation.Tests.csproj
dotnet restore "$project" --locked-mode
dotnet test --project "$project" --configuration Release --no-restore \
    --filter-trait Category=Equivalence --filter-class Sim.Validation.Tests.SpokaneEquivalenceTests
