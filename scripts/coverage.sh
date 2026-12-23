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

# module : threshold : test-projects (space-separated)
#
# A module may be exercised by SEVERAL test projects, and attributing it to one is wrong: Sim.Core's
# city model is tested from Sim.CityBuilder.Tests and Tests.Shared.Tests, not from Sim.Core.Tests.
# Measured when PLAN.md 1.1 landed: Sim.Core read 54.74% from the city tests alone and failed its
# gate, while the code was in fact well covered - the measurement was partial, not the tests. So
# runs are MERGED per module with coverlet --merge-with, and the threshold is applied to the merged
# total.
#
# ONE number per module, enforced against BOTH line and branch coverage. coverlet's --threshold
# takes a single value, and each --threshold-type it is given is checked against it, so the value
# must sit below the LOWER of the two measured figures. Branch coverage is the stronger signal -
# line coverage counts an untested `else` as covered if the `if` ran.
#
# A RATCHET: raise them as coverage rises. Lowering one to turn a red build green needs a recorded
# reason, or the gate decays into decoration.
# Measured 2026-12-09 after PLAN.md 1.1 (merged, generated code excluded):
#   Sim.Core         93.96 line / 88.73 branch  -> gate 85
#   Contracts        97.67 line / 100   branch  -> gate 88
#   Tests.Shared     86.19 line / 87.69 branch  -> gate 80  (was 72 before TestCityBuilder)
#   Sim.CityBuilder  82.43 line / 87.09 branch  -> gate 75  (newly gated)
# Measured 2026-12-12 in Phase 1.9:
#   Sim.Grid         98.07 line / 90.62 branch  -> gate 85
THRESHOLDS=(
  "Sim.Grid:85:Sim.Grid.Tests Sim.Host.Tests"
  "Sim.Core:85:Sim.Core.Tests Sim.CityBuilder.Tests Tests.Shared.Tests Sim.Host.Tests"
  "Contracts:88:Contracts.Tests Tests.Shared.Tests"
  "Tests.Shared:80:Tests.Shared.Tests"
  "Sim.CityBuilder:75:Sim.CityBuilder.Tests"
)

# Measured and reported, but not gated - see the header.
MEASURE_ONLY=(
  "Sim.Host:Sim.Host.Tests"
  "Vpp.Ingest:Vpp.Ingest.Tests"
  "Sim.Weather:Sim.Weather.Tests"
)

failed=0
gated=0
attempted=0

# Runs every test project that exercises one module, merging the hits, and applies the threshold to
# the merged total.
run_module() {
  local module="$1" threshold="$2" projects="$3"
  local module_dir="$out/$module"
  local merge_json="$module_dir/coverage.json"
  local log ran=0 names=()

  rm -rf "$module_dir"
  mkdir -p "$module_dir"

  for name in $projects; do
    local dir="$root/tests/$name/bin/$configuration/net11.0"
    local target=""

    # The apphost has no extension on Linux and .exe on Windows, so both are tried. coverlet needs
    # an ABSOLUTE path; a relative one fails with "The system cannot find the file specified".
    for cand in "$dir/$name" "$dir/$name.exe"; do
      [ -f "$cand" ] && target="$cand" && break
    done

    if [ -z "$target" ]; then
      echo "skip $name: no executable under $dir"
      continue
    fi

    names+=("$name")
    ran=$((ran + 1))

    local args=(
      "$dir"
      --target "$target"
      # Deliberately EMPTY: the native xunit.v3 executable is not the `dotnet test` CLI and rejects
      # its flags, exiting 3 and silently yielding 0% coverage.
      --targetargs ""
      --format json
      --format cobertura
      # Trailing separator matters: coverlet treats --output as a literal FILE name without it, so
      # the coverage.json the merge chain depends on is never written. Verified by measurement.
      --output "$module_dir/"
      --include "[$module]*"
      --exclude-by-attribute GeneratedCode
      --exclude-by-attribute DebuggerNonUserCode
      # Thresholds ask whether a line ran, not how often. Counting every hit made the day-long
      # simulation tests overrun the 20-minute CI limit: 88 s against 11 s for two of them, with
      # identical line, branch and method coverage.
      --single-hit
    )

    # Accumulate into the previous run's json. Without this each run would overwrite the last and
    # the threshold would see only one project's view of the module.
    if [ -f "$merge_json" ]; then
      args+=(--merge-with "$merge_json")
    fi

    # The threshold is applied only on the LAST project, when every project's hits are merged in.
    # Applying it earlier would fail on a partial measurement, which is exactly the bug this
    # function exists to fix.
    local is_last=0
    [ "$name" = "${projects##* }" ] && is_last=1

    if [ -n "$threshold" ] && [ "$is_last" -eq 1 ]; then
      args+=(
        --threshold "$threshold"
        --threshold-type line
        --threshold-type branch
        --threshold-stat total
      )
    fi

    echo "::group::coverage $module via $name"
    log=$(mktemp)
    if dotnet coverlet "${args[@]}" 2>&1 | tee "$log"; then
      echo "ok   $module via $name"
    else
      local rc=${PIPESTATUS[0]}

      # Distinguish "genuinely under-covered" from "measured nothing". Zero instrumentation reports
      # 0% and therefore trips any threshold, which reads as a coverage regression when it is really
      # a broken measurement. That exact confusion cost a CI run: ContinuousIntegrationBuild=true
      # rewrites PDB source paths, coverlet then finds no local source documents, and every module
      # silently measured 0% - for weeks, because the step did not gate.
      if grep -q "No modules were instrumented" "$log"; then
        echo "ERROR $module: coverlet instrumented NOTHING - a broken measurement, not low" >&2
        echo "      coverage. Usual cause: PDB source paths do not resolve, which happens when" >&2
        echo "      ContinuousIntegrationBuild is on. Build with -p:DeterministicSourcePaths=false." >&2
      elif [ -n "$threshold" ] && [ "$is_last" -eq 1 ] && [ "$rc" -eq 2 ]; then
        echo "FAIL $module is below its $threshold% line or branch threshold (merged over $projects)" >&2
      else
        echo "ERROR coverlet failed for $module via $name (exit $rc)" >&2
      fi
      failed=1
    fi
    rm -f "$log"
    echo "::endgroup::"
  done

  if [ "$ran" -eq 0 ]; then
    echo "skip $module: no test project produced an executable"
    return 0
  fi

  if [ -n "$threshold" ]; then
    gated=$((gated + 1))
  fi

  return 0
}

for entry in "${THRESHOLDS[@]}"; do
  IFS=':' read -r module threshold projects <<< "$entry"
  attempted=$((attempted + 1))
  run_module "$module" "$threshold" "$projects"
done

for entry in "${MEASURE_ONLY[@]}"; do
  IFS=':' read -r module projects <<< "$entry"
  run_module "$module" "" "$projects"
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
