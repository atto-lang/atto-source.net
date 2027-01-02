#!/bin/sh
# Run two programs of verification/fixtures/owned-coverage-v1 with coverage counters: guest.atto, and
# files/main.atto with the two files it imports. Each site and its hits must be those of the .sites
# file, which atto-source.cranelift counted for the same source.
#   ci/test-nominal-coverage.sh COMPILER_DIR RUNTIME_DIR
# scripts/compile-shared-program.sh says how to build both folders. Needs jq.
set -eu
[ $# -eq 2 ] || { echo "usage: $0 COMPILER_DIR RUNTIME_DIR" >&2; exit 2; }
root=$(cd "$(dirname "$0")/.." && pwd -P)
fixtures=$root/verification/fixtures/owned-coverage-v1
work=$(cd "$(mktemp -d)" && pwd -P)
trap 'rm -rf "$work"' EXIT
for name in guest files; do
  source=$fixtures/$name.atto unit=src/$name.atto
  [ "$name" != files ] || { source=$fixtures/files/main.atto unit=main.atto; }
  ATTO_COVERAGE_UNIT=$unit "$root/scripts/compile-shared-program.sh" "$1" "$2" "$source" "$work/$name"
  "$root/scripts/compile-shared-program.sh" "$1" "$2" "$source" "$work/$name.plain"
  sites=$(jq '.sites | length' "$work/$name.map.json")
  expected=0 status=0
  "$work/$name.plain" > "$work/plain.out" || expected=$?
  ATTO_COVERAGE_RECEIPT=$work/$name.receipt ATTO_COVERAGE_SITES=$sites "$work/$name" > "$work/counted.out" || status=$?
  [ "$status" -eq "$expected" ] || { echo "FAIL $name: exit $status with counters, $expected without" >&2; exit 1; }
  diff "$work/plain.out" "$work/counted.out"
  # The counters follow five 64-bit values.
  od -An -v -t d8 -j 40 "$work/$name.receipt" | tr -s ' ' '\n' | sed '/^$/d' > "$work/hits"
  jq -r '.sites[] | "\(.semantic_id | sub("^src/guest.atto::"; "")) \(.kind) \(.line):\(.column)"' "$work/$name.map.json" |
    paste -d ' ' - "$work/hits" | diff "$fixtures/$name.sites" -
  echo "PASS nominal coverage of $name: $sites sites, exit $status"
done
