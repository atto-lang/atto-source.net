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
  dotnet "$compiler" "$work/$id.atto" "$work/$id.dll"
  test -s "$work/$id.dll"
  test "$("$host" "$work/$id.dll")" = "$expected"
  pass=$((pass+1))
}
negative() {
  local id=$1 body=$2
  printf 'pub fnc main(): int { %s }\n' "$body" > "$work/$id.atto"
  if dotnet "$compiler" "$work/$id.atto" "$work/$id.dll" > "$work/$id.out" 2> "$work/$id.err"; then exit 1; fi
  test ! -e "$work/$id.dll"
  test -s "$work/$id.err"
  reject=$((reject+1))
}
positive angle 'const f = <int> |int x| -> x*2; return f(21);' 42
positive bullet 'const f = int • |x: int| -> x*2; return f(21);' 42
positive nullary 'const f = <int> || -> 42; return f();' 42
positive block 'const f = int • |int x| -> { return x*2; }; return f(21);' 42
positive capture 'const offset = 2; const f = <int> |int x| -> x+offset; return f(40);' 42
positive shadow 'const x = 99; const f = int • |int x| -> x+2; return f(40);' 42
positive wide 'const f = <int> |int x| -> x+1; return f(9223372036854775806);' 9223372036854775807
negative unknown 'const f = <int> |int x| -> x+offset; return f(40);'
negative mutable 'let offset = 2; const f = <int> |int x| -> x+offset; return f(40);'
negative duplicate 'const f = int • |int x| : int -> x; return f(42);'
negative wrong 'const f = <bool> |int x| -> x; return f(42);'
negative arity 'const f = <int> |int x| -> x; return f();'
negative escape 'const f = <int> |int x| -> x; return f;'
test "$pass" = 7; test "$reject" = 6
echo "DIRECT_CIL_LEADING_SCALAR_PASS guests=$pass rejected=$reject"
