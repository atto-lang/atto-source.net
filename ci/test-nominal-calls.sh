#!/bin/sh
# Run four programs of verification/fixtures/owned-coverage-v1 with call counts (docs/call-counts-v1.md).
#   ci/test-nominal-calls.sh COMPILER_DIR RUNTIME_DIR
# calls.atto and members.atto must have the counts of their .expected files: function, entered,
# returned, failed. atto-source.cranelift has the same files and counts. Every call
# of guest.atto and of files/main.atto, a program of three files, returns, as often as the .sites
# file says that the function was entered. Needs jq.
set -eu
[ $# -eq 2 ] || { echo "usage: $0 COMPILER_DIR RUNTIME_DIR" >&2; exit 2; }
root=$(cd "$(dirname "$0")/.." && pwd -P)
fixtures=$root/verification/fixtures/owned-coverage-v1
work=$(cd "$(mktemp -d)" && pwd -P)
trap 'rm -rf "$work"' EXIT
for name in guest files; do
  awk '$2 == "function" { print $1, $4, $4, 0 }' "$fixtures/$name.sites" > "$work/$name.expected"
done
cp "$fixtures/calls.expected" "$fixtures/members.expected" "$work/"
for name in calls members guest files; do
  source=$fixtures/$name.atto unit=src/$name.atto
  [ "$name" != files ] || { source=$fixtures/files/main.atto unit=main.atto; }
  ATTO_CALLS_UNIT=$unit "$root/scripts/compile-shared-program.sh" "$1" "$2" "$source" "$work/$name"
  "$root/scripts/compile-shared-program.sh" "$1" "$2" "$source" "$work/$name.plain"
  functions=$(jq '.sites | length' "$work/$name.map.json")
  expected=0 status=0
  "$work/$name.plain" > "$work/plain.out" || expected=$?
  ATTO_CALL_COUNTS=$work/$name.counts ATTO_CALL_FUNCTIONS=$functions "$work/$name" > "$work/counted.out" || status=$?
  [ "$status" -eq "$expected" ] || { echo "FAIL $name: exit $status with counters, $expected without" >&2; exit 1; }
  diff "$work/plain.out" "$work/counted.out"
  # Rows of five 32-bit values follow a header of 24 bytes.
  od -An -v -t u4 -j 24 "$work/$name.counts" | tr -s ' ' '\n' | sed '/^$/d' | paste -d ' ' - - - - - > "$work/rows"
  jq -r '.sites[].semantic_id | sub("^src/[a-z]*.atto::"; "")' "$work/$name.map.json" | paste -d ' ' - "$work/rows" |
    awk '$2 != NR { print "row", $2, "is number", NR } { print $1, $3, $4, $5 }' | diff "$work/$name.expected" -
  echo "PASS call counts of $name: $functions functions, exit $status"
done
