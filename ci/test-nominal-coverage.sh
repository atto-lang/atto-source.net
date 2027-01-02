#!/bin/sh
# Run verification/fixtures/owned-coverage-v1/guest.atto with coverage counters and compare each
# site and its hits with guest.sites, which atto-source.cranelift counted for the same source.
#   ci/test-nominal-coverage.sh COMPILER_DIR RUNTIME_DIR
# scripts/compile-shared-program.sh says how to build both folders. Needs jq.
set -eu
[ $# -eq 2 ] || { echo "usage: $0 COMPILER_DIR RUNTIME_DIR" >&2; exit 2; }
root=$(cd "$(dirname "$0")/.." && pwd -P)
guest=$root/verification/fixtures/owned-coverage-v1/guest
work=$(cd "$(mktemp -d)" && pwd -P)
trap 'rm -rf "$work"' EXIT
ATTO_COVERAGE_UNIT=src/guest.atto "$root/scripts/compile-shared-program.sh" "$1" "$2" "$guest.atto" "$work/counted"
"$root/scripts/compile-shared-program.sh" "$1" "$2" "$guest.atto" "$work/plain"
sites=$(jq '.sites | length' "$work/counted.map.json")
expected=0 status=0
"$work/plain" > "$work/plain.out" || expected=$?
ATTO_COVERAGE_RECEIPT=$work/receipt ATTO_COVERAGE_SITES=$sites "$work/counted" > "$work/counted.out" || status=$?
[ "$status" -eq "$expected" ] || { echo "FAIL exit $status with counters, $expected without" >&2; exit 1; }
diff "$work/plain.out" "$work/counted.out"
# The counters follow five 64-bit values.
od -An -v -t d8 -j 40 "$work/receipt" | tr -s ' ' '\n' | sed '/^$/d' > "$work/hits"
jq -r '.sites[] | "\(.semantic_id | sub("^src/guest.atto::"; "")) \(.kind) \(.line):\(.column)"' "$work/counted.map.json" |
  paste -d ' ' - "$work/hits" | diff "$guest.sites" -
echo "PASS nominal coverage: $sites sites, exit $status"
