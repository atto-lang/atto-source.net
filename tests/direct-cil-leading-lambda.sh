#!/usr/bin/env bash
set -euo pipefail
# The caller supplies a compiler DLL and an executable host adapter that
# prints the actual i64 result from the compiled guest assembly.
compiler=$1
host=$2
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
pass=0
reject=0
positive() {
  local id=$1 body=$2 expected=$3
  printf 'pub fnc main(): int { %s }\n' "$body" > "$work/$id.atto"
  timeout 30 dotnet "$compiler" "$work/$id.atto" "$work/$id.dll"
  test -s "$work/$id.dll"
  "$host" "$work/$id.dll" > "$work/$id.actual"
  cmp -s "$work/$id.actual" <(printf '%s\n' "$expected")
  pass=$((pass+1))
}
negative() {
  local id=$1 body=$2 diagnostic=$3 status=0
  printf 'pub fnc main(): int { %s }\n' "$body" > "$work/$id.atto"
  timeout 30 dotnet "$compiler" "$work/$id.atto" "$work/$id.dll" > "$work/$id.out" 2> "$work/$id.err" || status=$?
  if [[ "$status" != 2 ]] || ! grep -Fxq "$diagnostic" "$work/$id.err" || [[ -s "$work/$id.out" || -e "$work/$id.dll" ]]; then
    echo "DIRECT_CIL_LAMBDA_REJECTION_FAILED id=$id status=$status" >&2
    cat "$work/$id.err" >&2
    exit 1
  fi
  echo "DIRECT_CIL_LAMBDA_REJECTION_PASS id=$id status=$status"
  reject=$((reject+1))
}
positive angle 'const f = <int> |int x| -> x*2; return f(21);' 42
positive bullet 'const f = int • |x: int| -> x*2; return f(21);' 42
positive nullary 'const f = <int> || -> 42; return f();' 42
positive block 'const f = int • |int x| -> { return x*2; }; return f(21);' 42
positive capture 'const offset = 2; const f = <int> |int x| -> x+offset; return f(40);' 42
positive shadow 'const x = 99; const f = int • |int x| -> x+2; return f(40);' 42
positive wide 'const f = <int> |int x| -> x+1; return f(9223372036854775806);' 9223372036854775807
negative unknown 'const f = <int> |int x| -> x+offset; return f(40);' 'E_LEADING_LAMBDA: unknown capture'
negative mutable 'let offset = 2; const f = <int> |int x| -> x+offset; return f(40);' 'E_PARSE: expected const; got let'
negative duplicate 'const f = int • |int x| : int -> x; return f(42);' 'E_PARSE: expected ->; got :'
negative wrong 'const f = <bool> |int x| -> x; return f(42);' 'E_PARSE: expected int; got bool'
negative arity 'const f = <int> |int x| -> x; return f();' 'E_LEADING_LAMBDA: arguments must be closed scalar arithmetic'
negative escape 'const f = <int> |int x| -> x; return f;' 'E_PARSE: expected (; got ;'
test "$pass" = 7; test "$reject" = 6
echo "DIRECT_CIL_LEADING_SCALAR_PASS guests=$pass rejected=$reject"
