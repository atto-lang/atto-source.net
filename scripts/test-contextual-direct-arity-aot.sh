#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
compiler=compiler/Atto.Cil.Compiler/Atto.Cil.Compiler.csproj
host=tests/Atto.Cil.Guest.Host/Atto.Cil.Guest.Host.csproj
mkdir -p artifacts
guest=artifacts/AttoGuest.dll
work="$(mktemp -d)"
trap 'rm -rf "$work"; rm -f "$guest"' EXIT
dotnet build "$compiler" -c Release
compile() { dotnet run --no-build -c Release --project "$compiler" -- "$1" "$2"; }
program() { printf 'define class Scale as pub static fnc apply::(%s)(%s) -> int { return %s; } end fnc main() -> int { %s }\n' "$1" "$2" "$3" "$4"; }
eight='int a,int b,int c,int d,int e,int f,int g,int h'
seven='int a,int b,int c,int d,int e,int f,int g'
sum='a+b+c+d+e+f+g+h'
program "$eight" '' "$sum" 'return Scale::(1,2,3,4,5,6,7,14).apply();' >"$work/eight.atto"
program "$eight" '' 'a+2*b+3*c+4*d+5*e+6*f+7*g+h' 'return Scale::(h=14,g=1,f=1,e=1,d=1,c=1,b=1,a=1).apply();' >"$work/named.atto"
program "$seven" 'int h' "$sum" 'return Scale::(g=7,f=6,e=5,d=4,c=3,b=2,a=1).apply(14);' >"$work/seven-plus-one.atto"
for name in eight named seven-plus-one; do
  rm -f "$guest"
  compile "$work/$name.atto" "$guest"
  test -s "$guest"
  dotnet build "$host" -c Release -t:Rebuild
  rc=0; dotnet run --no-build -c Release --project "$host" || rc=$?
  test "$rc" = 42
  dotnet publish "$host" -c Release -r linux-x64 -p:PublishAot=true --self-contained true -o "$work/native-$name"
  rc=0; "$work/native-$name/Atto.Cil.Guest.Host" || rc=$?
  test "$rc" = 42
  echo "CONTEXT_ARITY_CORECLR_NATIVEAOT_PASS $name"
done
program "$eight,int z" '' "$sum" 'return Scale::(1,2,3,4,5,6,7,14,0).apply();' >"$work/bad-schema.atto"
program "$eight" 'int z' "$sum" 'return Scale::(1,2,3,4,5,6,7,14).apply(0);' >"$work/bad-total.atto"
program "$eight" '' "$sum" 'return Scale::(1,2,3,4,5,6,7,14,0).apply();' >"$work/bad-actual.atto"
program "$eight" '' "$sum" 'return Scale::(a=1,b=2,c=3,d=4,e=5,f=6,g=7,g=14).apply();' >"$work/bad-duplicate.atto"
program "$eight" '' "$sum" 'const x=Scale::(1,2,3,4,5,6,7,14); return x.apply();' >"$work/bad-stored.atto"
program 'int super' 'int value' 'value' 'return Scale::(1).apply(42);' >"$work/bad-receiver.atto"
for file in "$work"/bad-*.atto; do
  rm -f "$work/rejected.dll"
  rc=0; compile "$file" "$work/rejected.dll" >"$work/out" 2>"$work/err" || rc=$?
  test "$rc" = 2
  grep -Fq E_CONTEXT_PROFILE: "$work/err"
  test ! -e "$work/rejected.dll"
  echo "CONTEXT_ARITY_REJECT $(basename "$file")"
done
