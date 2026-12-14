#!/usr/bin/env bash
set -euo pipefail

gate="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/check-benchmark-allocations.sh"
work=$(mktemp -d)
csv="$work/scale-report.csv"
log="$work/gate.log"
trap 'rm -f -- "$csv" "$log"; rmdir -- "$work"' EXIT

cat > "$csv" <<'CSV'
"Method",Mean,Description,Allocated
ReferenceWindow,"4,354.70 ms","winter, ""dispatch""",0 B
"EventDrivenWindow","2,446.15 ms",,-
ParallelStep,"2,446.15 ms",orchestration,32 B
CSV
# Match BenchmarkDotNet's CRLF reports and its zero-allocation marker.
awk '{ printf "%s\r\n", $0 }' "$csv" > "$log"
mv -- "$log" "$csv"
if ! bash "$gate" "$work" > "$log" 2>&1; then
  cat "$log" >&2
  echo "The gate rejected valid zero allocations after quoted fields." >&2
  exit 1
fi
grep -Fq 'ok   ReferenceWindow: 0 B' "$log"
grep -Fq 'ok   EventDrivenWindow: -' "$log"
grep -Fq 'note ParallelStep allocated 32 B - permitted' "$log"

expect_failure() {
  local message="$1"
  if bash "$gate" "$work" > "$log" 2>&1; then
    cat "$log" >&2
    echo "The gate accepted an invalid report." >&2
    exit 1
  fi
  grep -Fq "$message" "$log"
}

cat > "$csv" <<'CSV'
Method,Mean,Allocated
ReferenceWindow,"4,354.70 ms",32 B
CSV
expect_failure 'FAIL ReferenceWindow allocated 32 B, expected none'

printf 'Method,Mean,Allocated\n' > "$csv"
expect_failure 'no benchmark rows'

printf 'Method,Mean,Allocated\nReferenceWindow,"4,354.70 ms,0 B\n' > "$csv"
expect_failure 'malformed CSV row'

if bash "$gate" "$work" DeviceKernelBenchmarks > "$log" 2>&1; then
  echo "The gate accepted a missing required suite." >&2
  exit 1
fi
grep -Fq 'missing benchmark report for DeviceKernelBenchmarks' "$log"

echo "The benchmark allocation gate handled quoted fields and rejected invalid measurements."
