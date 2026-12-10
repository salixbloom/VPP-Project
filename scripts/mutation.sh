#!/usr/bin/env bash
# Runs Stryker.NET mutation testing (PLAN.md 0.7).
#
# Usage: mutation.sh [repo-root]
#
# TEST RUNNER: --test-runner mtp is REQUIRED, not a preference. This repo runs xunit.v3 on
# Microsoft.Testing.Platform and references no Microsoft.NET.Test.Sdk, so Stryker's default VSTest
# runner cannot discover a single test - it fails with "Could not find testhost for test source".
# That is the same VSTest/MTP incompatibility that shaped the test setup in 0.2. Note the valid
# values are vstest and mtp; "dotnettest" is NOT one, and passing it is silently ignored.
#
# CONFIG FILE: passed explicitly. Stryker reads stryker-config.json from the CURRENT directory, and
# each project is mutated from its own directory, so without --config-file the root config is
# silently ignored and the thresholds do not apply.
set -uo pipefail

root="${1:-$(pwd)}"
config="$root/stryker-config.json"

if [ ! -f "$config" ]; then
  echo "ERROR: no stryker-config.json at '$config'." >&2
  exit 1
fi

# project-directory : test-project (relative to the project directory)
#
# PLAN.md 0.7 names Sim.Core AND Sim.Grid. Only Sim.Core can run today: Sim.Grid contains nothing
# but AssemblyMarker and Sim.Grid.Tests contains no tests, so Stryker exits 1 with "No test
# detected" - which would fail nightly every night for a reason unrelated to the code. Sim.Grid is
# therefore configured but skipped until PLAN.md 1.x gives it logic and tests, and the skip is
# LOUD: see the check below, which fails if a skipped project has quietly gained tests.
TARGETS=(
  "src/Sim.Core:../../tests/Sim.Core.Tests/Sim.Core.Tests.csproj"
)

PENDING=(
  "src/Sim.Grid:tests/Sim.Grid.Tests"
)

failed=0
ran=0

for entry in "${TARGETS[@]}"; do
  IFS=':' read -r project_dir test_project <<< "$entry"

  echo "::group::mutation $project_dir"
  if (cd "$root/$project_dir" && dotnet stryker \
        --test-project "$test_project" \
        --config-file "$config" \
        --test-runner mtp); then
    echo "ok   $project_dir met the break threshold"
    ran=$((ran + 1))
  else
    rc=$?
    # Stryker exits non-zero when the score is below the configured break threshold, which is the
    # gate working. It also exits non-zero when it cannot run at all; both must fail the job, but
    # the message should not claim to know which.
    echo "FAIL $project_dir: Stryker exited $rc (score below break threshold, or it could not run)" >&2
    failed=1
  fi
  echo "::endgroup::"
done

# A pending project that has gained tests should be promoted, not left silently unmutated.
for entry in "${PENDING[@]}"; do
  IFS=':' read -r project_dir test_dir <<< "$entry"

  if grep -rqE "\[Fact\]|\[Theory\]" "$root/$test_dir" --include="*.cs" 2>/dev/null; then
    echo "FAIL $test_dir now contains tests, so $project_dir is no longer legitimately skipped." >&2
    echo "     Move it from PENDING to TARGETS in this script." >&2
    failed=1
  else
    echo "skip $project_dir: $test_dir has no tests yet (PLAN.md 1.x)"
  fi
done

if [ "$ran" -eq 0 ]; then
  echo "ERROR: no project was mutated, so this run enforced nothing." >&2
  exit 1
fi

echo "Mutation testing ran for $ran project(s)."
exit "$failed"
