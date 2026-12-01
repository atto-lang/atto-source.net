#!/usr/bin/env bash
set -euo pipefail
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
i=0
run_guest() {
  i=$((i+1))
  local out="$work/out-$i" app
  printf '%s\n' "$1" > "$work/guest.atto"
  bash scripts/publish-linux.sh "$work/guest.atto" "$out"
  app="$out/linux-x64/oreslang-app"
  test -x "$app"
  bash verification/assert-linux-native-release.sh "$app"
  timeout 10s "$app" > "$work/stdout" 2> "$work/stderr"
  printf '42\n' > "$work/expected"
  cmp "$work/stdout" "$work/expected"
  test ! -s "$work/stderr"
  sha256sum "$work/guest.atto" "$app"
}
for marker in '^?' 'return?'; do
  run_guest "pub fnc main(): int { $marker 0; $marker 42; return 1; }"
done
for marker in '^?=' 'return?='; do
  run_guest "pub fnc main(): int { $marker 0 42; $marker [1,42] 42; return 1; }"
done
test "$i" = 4
echo "NET_CONDITIONAL_RETURN_NATIVE_PASS guests=$i"
