#!/bin/sh
# Build one Atto program, with the units next to it, into a runnable file.
#
#   compile-shared-program.sh COMPILER_DIR RUNTIME_DIR SOURCE.atto OUTPUT
#
# COMPILER_DIR and RUNTIME_DIR come from:
#   dotnet build compiler/Ores.Net.Compiler -c Release -o COMPILER_DIR
#   dotnet build runtime/Ores.Net.Runtime.Http -c Release -o RUNTIME_DIR
#
# OUTPUT prints main's value and exits with it. It runs on CoreCLR, so it checks the
# compiler's output, not a NativeAOT build.
#
# With ATTO_COVERAGE_UNIT=UNIT the program gets coverage counters and OUTPUT.map.json is their
# map. OUTPUT then also needs ATTO_COVERAGE_RECEIPT and ATTO_COVERAGE_SITES; see
# docs/coverage-cil-v1.md. With ATTO_CALLS_UNIT=UNIT it gets call counts instead, and OUTPUT needs
# ATTO_CALL_COUNTS and ATTO_CALL_FUNCTIONS; see docs/call-counts-v1.md.
set -eu
[ $# -eq 4 ] || { echo "usage: $0 COMPILER_DIR RUNTIME_DIR SOURCE.atto OUTPUT" >&2; exit 2; }
compiler=$1 runtime=$2 source=$3 output=$4
dotnet=${DOTNET:-dotnet}
root=$(cd "$(dirname "$source")" && pwd -P)
work=$output.net
mkdir -p "$work"
work=$(cd "$work" && pwd -P)

start= receipt=
scripts=$(cd "$(dirname "$0")" && pwd -P)
if [ -n "${ATTO_COVERAGE_UNIT:-}" ]; then
  "$dotnet" "$compiler/oresnet.dll" emit-coverage-nominal-csharp-v1 "$root/$(basename "$source")" "$ATTO_COVERAGE_UNIT" \
    --map "$output.map.json" --out "$work/Program.g.cs"
  receipt=$scripts/coverage-receipt-at-exit.cs
  start='CoverageReceiptAtExit.Enable();\n'
elif [ -n "${ATTO_CALLS_UNIT:-}" ]; then
  "$dotnet" "$compiler/oresnet.dll" emit-profile-nominal-csharp-v1 "$root/$(basename "$source")" "$ATTO_CALLS_UNIT" \
    --map "$output.map.json" --out "$work/Program.g.cs"
  receipt=$scripts/call-counts-at-exit.cs
  start='CallCountsAtExit.Enable();\n'
else
  "$dotnet" "$compiler/oresnet.dll" emit-owned-nominal-modules-csharp "$root/$(basename "$source")" \
    --root "$root" --out "$work/Program.g.cs" > "$work/receipt.json"
fi

if grep -q 'public static async Task<long> RunAsync()' "$work/Program.g.cs"; then
  call='await Oreslang.Generated.NominalProgram.RunAsync()'
else
  call='Oreslang.Generated.NominalProgram.Run()'
fi
printf "$start"'long value = %s;\nSystem.Console.WriteLine(value);\nreturn (int)value;\n' "$call" > "$work/Main.cs"

# Calling the C# compiler directly takes about a second; a project build takes several.
sdk=$("$dotnet" --list-sdks | tail -1 | sed 's/^\([^ ]*\) \[\(.*\)\]$/\2\/\1/')
version=$("$dotnet" --list-runtimes | sed -n 's/^Microsoft.NETCore.App \(10[^ ]*\) .*/\1/p' | tail -1)
framework=$("$dotnet" --list-runtimes | sed -n "s/^Microsoft.NETCore.App $version \[\(.*\)\]\$/\1/p")/$version
{
  echo '-nologo -noconfig -nostdlib -target:exe -optimize -unsafe -nullable:enable -langversion:latest -warn:0'
  for library in "$framework"/System*.dll "$framework"/Microsoft*.dll "$framework"/mscorlib.dll "$framework"/netstandard.dll; do
    case $library in *.Native.dll) ;; *) echo "-r:\"$library\"" ;; esac
  done
  for library in "$runtime"/Ores.*.dll "$runtime"/Atto.*.dll; do
    [ -f "$library" ] && echo "-r:\"$library\""
  done
  echo "-out:\"$work/Program.dll\" \"$work/Main.cs\" \"$work/Program.g.cs\" \"$work/Usings.cs\"${receipt:+ \"$receipt\"}"
} > "$work/build.rsp"
# The namespaces an SDK project imports by default.
for space in System System.IO System.Linq System.Collections.Generic System.Net.Http System.Threading System.Threading.Tasks; do
  echo "global using $space;"
done > "$work/Usings.cs"
"$dotnet" "$sdk/Roslyn/bincore/csc.dll" -shared "@$work/build.rsp" >&2
cp "$runtime"/*.dll "$work/"
printf '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"%s"}}}\n' "$version" \
  > "$work/Program.runtimeconfig.json"
printf '#!/bin/sh\nexec "%s" "%s" "$@"\n' "$(command -v "$dotnet")" "$work/Program.dll" > "$output"
chmod +x "$output"
