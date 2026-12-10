#!/usr/bin/env bash
# Gates the one benchmark measure that means the same thing on every machine: allocations.
#
# PLAN.md 1.2 and 1.15 require step kernels not to allocate. Absolute timings are NOT checked here -
# CI runs on shared runners whose throughput varies, so a threshold calibrated on a developer
# machine would either fail constantly or be loosened until it caught nothing. See
# benchmarks/baselines/README.md.
#
# Usage: check-benchmark-allocations.sh <results-directory>
set -euo pipefail

results_dir="${1:?usage: check-benchmark-allocations.sh <results-directory>}"

if [ ! -d "$results_dir" ]; then
  echo "ERROR: no results directory at '$results_dir'." >&2
  echo "Run the benchmarks first; a missing directory must fail rather than pass vacuously." >&2
  exit 1
fi

shopt -s nullglob
csvs=("$results_dir"/*-report.csv)
shopt -u nullglob

if [ "${#csvs[@]}" -eq 0 ]; then
  echo "ERROR: no *-report.csv in '$results_dir'." >&2
  echo "Benchmarks that produced no report cannot be checked, so this is a failure, not a pass." >&2
  exit 1
fi

failed=0
checked=0

for csv in "${csvs[@]}"; do
  echo "::group::allocations $(basename "$csv")"

  # Locate the Allocated column by NAME. BenchmarkDotNet's column set varies with the diagnosers
  # attached, so a fixed column index would silently read the wrong field.
  header=$(head -1 "$csv" | tr -d '\r')
  alloc_col=$(echo "$header" | awk -F',' '{for(i=1;i<=NF;i++){gsub(/^"|"$/,"",$i); if($i=="Allocated") print i}}')
  method_col=$(echo "$header" | awk -F',' '{for(i=1;i<=NF;i++){gsub(/^"|"$/,"",$i); if($i=="Method") print i}}')

  if [ -z "$alloc_col" ]; then
    echo "ERROR: no 'Allocated' column in $(basename "$csv")." >&2
    echo "The benchmark needs [MemoryDiagnoser] for this gate to mean anything." >&2
    failed=1
    echo "::endgroup::"
    continue
  fi

  while IFS= read -r line; do
    method=$(echo "$line" | awk -F',' -v c="$method_col" '{gsub(/^"|"$/,"",$c); print $c}')
    alloc=$(echo "$line" | awk -F',' -v c="$alloc_col" '{gsub(/^"|"$/,"",$c); print $c}')

    checked=$((checked + 1))

    # BenchmarkDotNet reports "-" when nothing was allocated and "0 B" when the diagnoser measured
    # zero. Both are acceptable; anything else is a regression.
    case "$alloc" in
      "-"|"0 B"|"0B"|"0")
        echo "ok   $method: $alloc"
        ;;
      *)
        echo "FAIL $method allocated $alloc, expected none" >&2
        failed=1
        ;;
    esac
  done < <(tail -n +2 "$csv" | tr -d '\r' | grep -v '^[[:space:]]*$')

  echo "::endgroup::"
done

if [ "$checked" -eq 0 ]; then
  echo "ERROR: no benchmark rows were checked." >&2
  echo "An empty report passes every assertion, which is why this is a failure." >&2
  exit 1
fi

echo "Checked $checked benchmark result(s) for allocations."
exit "$failed"
