#!/usr/bin/env bash
# Actual Atto source -> direct CIL -> CoreCLR and NativeAOT; fixed bridge only.
set -euo pipefail
compiler=compiler/Atto.Cil.Compiler/Atto.Cil.Compiler.csproj
host=tests/Atto.Cil.Guest.Host/Atto.Cil.Guest.Host.csproj
guest=artifacts/AttoGuest.dll
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p artifacts
dotnet build "$compiler" -c Release
run_exit() {
  local label="$1" expected="$2"; shift 2
  local status
  set +e
  "$@"
  status=$?
  set -e
  test "$status" = "$expected" || { echo "FAIL $label expected=$expected actual=$status" >&2; exit 1; }
  echo "PASS $label exit=$status"
}
for form in do braced predicate; do
  case "$form" in
    do) printf '%s\n' 'pub fnc main(): int { do switch 8 over case 7, 8: return 42; case -1: return 17; default: return 23; end; }' ;;
    braced) printf '%s\n' 'pub fnc main(): int { switch -1 over { case 7, 8: return 0; case -1: return 42; default: return 0; } }' ;;
    predicate) printf '%s\n' 'pub fnc main(): int { let int v = 7; do switch v over case v >= 5: return 42; case 7, 8: return 0; default: return 0; end; }' ;;
  esac > "$work/input.atto"
  rm -f "$guest"
  dotnet run --no-build -c Release --project "$compiler" -- "$work/input.atto" "$guest"
  test -s "$guest"
  dotnet build "$host" -c Release --no-incremental
  run_exit "CoreCLR-$form" 42 dotnet run --no-build -c Release --project "$host"
  dotnet publish "$host" -c Release -r linux-x64 -p:PublishAot=true --self-contained true -o "$work/aot-$form"
  run_exit "NativeAOT-$form" 42 "$work/aot-$form/Atto.Cil.Guest.Host"
done
for bad in \
  'pub fnc main(): int { switch 7 over case 7: return 42; default: return 0; end; }' \
  'pub fnc main(): int { do switch 7 over case 7, 7: return 42; default: return 0; end; }' \
  'pub fnc main(): int { do switch 7 over case 7: return 42; end; }' \
  'pub fnc main(): int { switch 7 over { case 7: return 42; default: return 0; end; } }' \
  'pub fnc main(): int { do switch 7 over case 7: return 42; default: return true; end; }'; do
  printf '%s\n' "$bad" > "$work/input.atto"
  rm -f "$work/rejected.dll"
  run_exit "rejection" 2 dotnet run --no-build -c Release --project "$compiler" -- "$work/input.atto" "$work/rejected.dll"
  test ! -e "$work/rejected.dll"
done
echo "SCALAR_SWITCH_NET_NATIVEAOT_PASS forms=3 rejection=5"
