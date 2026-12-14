#!/usr/bin/env bash
set -euo pipefail

work=$(mktemp -d)
log="$work/gate.log"
scale="$work/Sim.Benchmarks.CityScaleBenchmarks-report.csv"
publisher="$work/Sim.Benchmarks.CityPublisherBenchmarks-report.csv"
queue="$work/Sim.Benchmarks.EventQueueBenchmarks-report.csv"
trap 'rm -f -- "$scale" "$publisher" "$queue" "$log"; rmdir -- "$work"' EXIT

baseline=benchmarks/baselines
cp -- "$baseline/CityScaleBenchmarks.csv" "$scale"
cp -- "$baseline/CityPublisherBenchmarks.csv" "$publisher"
cp -- "$baseline/EventQueueBenchmarks.csv" "$queue"
gate=(dotnet run --project benchmarks/Sim.Benchmarks --configuration Release --no-build -- --check-throughput)

"${gate[@]}" full "$work" "$baseline" > "$log"

expect_failure() {
  if "${gate[@]}" "$1" "$work" "$baseline" > "$log" 2>&1; then
    echo "The throughput gate unexpectedly accepted the report." >&2
    exit 1
  fi
  if ! grep -Fq "$2" "$log"; then
    cat "$log" >&2
    echo "The throughput gate failed for an unexpected reason." >&2
    exit 1
  fi
}

cat > "$scale" <<'CSV'
Method,Homes,Mean
ReferenceWindow,10000,45.00 ms
EventDrivenWindow,10000,25.00 ms
CSV
"${gate[@]}" smoke "$work" "$baseline" > "$log"
expect_failure full 'Missing benchmark or baseline: CityScaleBenchmarks/ReferenceWindow/100000'

cat > "$scale" <<'CSV'
Method,Homes,Mean
ReferenceWindow,10000,45.00 ms
EventDrivenWindow,10000,42.00 ms
CSV
expect_failure smoke 'of reference time at 10000 homes'

cat > "$scale" <<'CSV'
Method,Homes,Mean
ReferenceWindow,10000,140.00 ms
EventDrivenWindow,10000,25.00 ms
CSV
expect_failure smoke 'exceeded 3x its stored time baseline'

printf 'Method,Homes,Mean\nReferenceWindow,10000,NA\n' > "$scale"
expect_failure smoke 'Invalid, unmeasured or duplicate benchmark'
echo "The throughput gate accepted measured reports and rejected missing or regressed measurements."
