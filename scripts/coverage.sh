#!/usr/bin/env bash
# Collects coverage per module and enforces a threshold where the measurement is meaningful
# (PLAN.md 0.7, "Coverage thresholds configured").
#
# Usage: coverage.sh <output-directory> [repo-root] [configuration]
#
# WHY PER-MODULE RATHER THAN ONE GLOBAL NUMBER
# --------------------------------------------
# coverlet instruments every assembly loaded by a test run, so a run of Sim.Core.Tests reports
# Contracts and Tests.Shared at 0% simply because it never touches them. Measured: that run's
# "Total" is 20.43% while Sim.Core itself is 92.85%. A global threshold would therefore be either
# meaningless or permanently red, and the fix - excluding modules per run with --include - is what
# makes a threshold mean "this module is covered".
#
# WHY GENERATED CODE IS EXCLUDED
# ------------------------------
# Contracts measures 67.05% line with generated protobuf included and 97.67% without. The missing
# third is Google's generated serializers, which nobody should be writing tests for. Worse, the
# figure would DECAY as the schema grows, so a threshold set against it would fail for a reason
# unrelated to test quality.
#
# WHY SOME MODULES HAVE NO THRESHOLD
# ----------------------------------
# Sim.Host (13.19%) and Vpp.Ingest (21.91%) are not untested - their behaviour is covered by the
# Integration and EndToEnd suites, which run each service as a SEPARATE PROCESS. This in-process
# instrumentation cannot see that, so a threshold here would punish code that is tested, by a
# mechanism that cannot observe it. ServiceDefaults is the same case. Cross-process coverage
# collection is out of scope for Phase 0; PLAN.md 2.x and 4.x can revisit.
set -uo pipefail

out="${1:?usage: coverage.sh <output-directory> [repo-root] [configuration]}"
root="${2:-$(pwd)}"
configuration="${3:-Release}"

mkdir -p "$out"

# test-project : module : threshold
#
# ONE number per module, enforced against BOTH line and branch coverage. coverlet's --threshold
# takes a single value, and each --threshold-type it is given is checked against it, so the value
# must sit below the LOWER of the two measured figures. Branch coverage is the stronger signal -
# line coverage counts an untested `else` as covered if the `if` ran - so gating only lines would
# have been the weaker choice.
#
# Measured 2026-12-09 (generated code excluded):
#   Sim.Core      92.85 line / 89.53 branch  -> gate 85
#   Contracts     97.67 line / 100   branch  -> gate 92
#   Tests.Shared  77.84 line / 80    branch  -> gate 72
#
# A RATCHET: raise them as coverage rises. Lowering one to turn a red build green needs a recorded
# reason, or the gate decays into decoration.
THRESHOLDS=(
  "Sim.Core.Tests:Sim.Core:85"
  "Contracts.Tests:Contracts:92"
  "Tests.Shared.Tests:Tests.Shared:72"
)

# Measured and reported, but not gated - see the header.
MEASURE_ONLY=(
  "Sim.Host.Tests:Sim.Host"
  "Vpp.Ingest.Tests:Vpp.Ingest"
  "Sim.CityBuilder.Tests:Sim.CityBuilder"
  "Sim.Grid.Tests:Sim.Grid"
  "Sim.Weather.Tests:Sim.Weather"
)

failed=0
gated=0
attempted=0

run_one() {
  local name="$1" module="$2" threshold="${3:-}"
  local dir="$root/tests/$name/bin/$configuration/net11.0"
  local target=""

  # The apphost has no extension on Linux and .exe on Windows, so both are tried. coverlet needs an
  # ABSOLUTE path; a relative one fails with "The system cannot find the file specified".
  for cand in "$dir/$name" "$dir/$name.exe"; do
    [ -f "$cand" ] && target="$cand" && break
  done

  if [ -z "$target" ]; then
    echo "skip $name: no executable under $dir"
    return 0
  fi

  local args=(
    "$dir"
    --target "$target"
    # Deliberately EMPTY: the native xunit.v3 executable is not the `dotnet test` CLI and rejects
    # its flags, exiting 3 and silently yielding 0% coverage.
    --targetargs ""
    --format cobertura
    --output "$out/$name.cobertura.xml"
    --include "[$module]*"
    --exclude-by-attribute GeneratedCode
    --exclude-by-attribute DebuggerNonUserCode
  )

  if [ -n "$threshold" ]; then
    # Verified by probe: coverlet exits 2 and prints "The total <type> coverage is below the
    # specified N" when a threshold is violated. This is a real gate, unlike the target's own exit
    # code, which coverlet does NOT propagate.
    args+=(
      --threshold "$threshold"
      --threshold-type line
      --threshold-type branch
      --threshold-stat total
    )
  fi

  if [ -n "$threshold" ]; then
    attempted=$((attempted + 1))
  fi

  echo "::group::coverage $name ($module)"
  local log
  log=$(mktemp)
  if dotnet coverlet "${args[@]}" 2>&1 | tee "$log"; then
    if [ -n "$threshold" ]; then
      echo "ok   $module meets the $threshold% line AND branch threshold"
      gated=$((gated + 1))
    else
      echo "ok   $module measured (not gated)"
    fi
  else
    local rc=${PIPESTATUS[0]}

    # Distinguish "genuinely under-covered" from "measured nothing". Zero instrumentation reports
    # 0% and therefore trips any threshold, which reads as a coverage regression when it is really
    # a broken measurement. That exact confusion cost a CI run: ContinuousIntegrationBuild=true
    # rewrites PDB source paths, coverlet then finds no local source documents, and every module
    # silently measured 0% - for weeks, because the step did not gate.
    if grep -q "No modules were instrumented" "$log"; then
      echo "ERROR $module: coverlet instrumented NOTHING - this is a broken measurement, not low" >&2
      echo "      coverage. Usual cause: PDB source paths do not resolve, which happens when" >&2
      echo "      ContinuousIntegrationBuild is on. Build with -p:DeterministicSourcePaths=false." >&2
    elif [ -n "$threshold" ] && [ "$rc" -eq 2 ]; then
      echo "FAIL $module is below its $threshold% line or branch threshold" >&2
    else
      echo "ERROR coverlet failed for $name (exit $rc)" >&2
    fi
    failed=1
  fi
  rm -f "$log"
  echo "::endgroup::"
}

for entry in "${THRESHOLDS[@]}"; do
  IFS=':' read -r name module threshold <<< "$entry"
  run_one "$name" "$module" "$threshold"
done

for entry in "${MEASURE_ONLY[@]}"; do
  IFS=':' read -r name module <<< "$entry"
  run_one "$name" "$module"
done

if [ "$attempted" -eq 0 ]; then
  echo "ERROR: no module was gated - every threshold was SKIPPED." >&2
  echo "This run enforced nothing, which is a failure, not a pass." >&2
  exit 1
fi

if [ "$gated" -eq 0 ]; then
  # Reached when thresholds ran and all of them failed. The earlier version reported this as
  # "every threshold was skipped", which was wrong and sent the first real failure down the wrong
  # path entirely.
  echo "ERROR: all $attempted gated module(s) failed - see the failures above." >&2
  exit 1
fi

echo "Enforced coverage thresholds on $gated module(s)."
ls -la "$out"
exit "$failed"
