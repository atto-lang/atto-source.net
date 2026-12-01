#!/usr/bin/env bash
set -euo pipefail
profile="${1:-canonical}"
case "$profile" in
  canonical) fixture=contracts/atto-parity-v1/vrtl_dsp_const_set.atto; blob=82383c52ee509a95df805c33d498d3dc2f4b6a7c ;;
  historical) fixture=contracts/atto-parity-v1/vrtl_dsp.atto; blob=db4f9b451b28dfe5bfb3383febd05d37999dc0db ;;
  *) echo "Unknown DSP profile" >&2; exit 1 ;;
esac
test "$(git hash-object --no-filters "$fixture")" = "$blob"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
run_guest() {
  local name="$1" rc=0 out="artifacts/vrtl-dsp-$profile-$1"
  bash scripts/publish-linux.sh "$work/$name.atto" "$out"
  local app="$out/linux-x64/oreslang-app"
  test -x "$app"
  readelf -h "$app" | grep -E 'Class:[[:space:]]*ELF64'
  timeout 10s "$app" >"$work/stdout" 2>"$work/stderr" || rc=$?
  test "$rc" = 0
  printf '42\n' > "$work/expected"
  cmp "$work/stdout" "$work/expected"
  test ! -s "$work/stderr"
  sha256sum "$app"
  echo "VRTL_NET_DSP profile=$profile name=$name result=42"
}
cat "$fixture" > "$work/fixture.atto"
printf '\npub fnc main(): int { return vrtl_dsp_fixture(); }\n' >> "$work/fixture.atto"
run_guest fixture
cat "$fixture" > "$work/matrix.atto"
printf '\npub fnc main(): int {\n' >> "$work/matrix.atto"
cases=0
invalid=-9223372036854775807
for n in 1 2 3 7 256 1023 32768 65535 65536; do
  lo=$((-32768*n)); hi=$((32767*n))
  for sum in "$lo" "$((lo+1))" "$((-n-1))" -1 0 1 "$((n+1))" "$((hi-1))" "$hi" "$((lo-1))" "$((hi+1))"; do
    want=$invalid
    if ((sum>=lo && sum<=hi)); then want=$((sum/n)); fi
    cases=$((cases+1))
    printf 'if vrtl_dsp_average(%s,%s) neq %s then return 1; fi\n' "$sum" "$n" "$want" >> "$work/matrix.atto"
  done
done
for n in -1 0 65537 9223372036854775807; do
  cases=$((cases+1))
  printf 'if vrtl_dsp_average(0,%s) neq %s then return 1; fi\n' "$n" "$invalid" >> "$work/matrix.atto"
done
printf 'return 42; }\n' >> "$work/matrix.atto"
test "$cases" = 103
run_guest matrix
echo "VRTL_NET_DSP profile=$profile fixture_checks=12 matrix_cases=$cases failures=0"
