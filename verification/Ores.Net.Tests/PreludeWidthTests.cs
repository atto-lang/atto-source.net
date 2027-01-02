using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Ores.Net.Compiler;

/// <summary>int, i64 and int64 are one type with no import; 8/16/32-bit aliases share checked local arithmetic.
/// Checked helper parameters and results use the existing i64 ABI carrier.</summary>
internal static class PreludeWidthTests
{
    private static readonly string[] Same = ["int", "i64", "int64"];
    private static readonly string[] Sized = ["i8", "int8", "i16", "int16", "i32", "int32",
        "u8", "uint8", "u16", "uint16", "u32", "uint32", "u64", "uint64"];
    // A second function selects the structured reader.
    private const string Keep = "fnc keep(int x): int { return x; } ";

    public static void Run()
    {
        Check(Keep + "fnc main(): int { val int n = 42; return keep(n); }");
        Check("fnc id(string s): string {return s;} fnc main(): int {val string s = \"x🌲\"; if id(s) == \"x🌲\" {return 42;} return 0;}");
        Check(Keep + "fnc main(): int {let s: string = \"before\"; set s <- \"after\"; if s != \"before\" {return 42;} return 0;}");
        DenyAny(Keep + "fnc main(): int {val string s = 42; return 42;}");
        DenyAny(Keep + "fnc main(): int {val string s = \"\\uD800\"; return 42;}");
        DenyAny(Keep + "fnc main(): int {val string s = \"x\"; val string t = s + s; return 42;}");
        const string Vector = Keep + "fnc main():int {val Vector<int> v = [0,41,42]; ";
        Check(Vector + "return v[1:][1];}");
        Check(Vector + "return v.slice(1,3)[0] + v.len() - 2;}");
        Check(Vector + "return v[2];}");
        DenyAny(Vector + "val Array<int> a = v; return a[0];}");
        DenyAny(Vector + "v[1] = 42; return v[1];}");
        DenyAny(Vector + "v.add(42); return v[0];}");
        DenyAny(Keep + "fnc main():int {val Vector<bool> v = [1,2]; return v[0];}");
        const string Mixed = Keep + "fnc main():int {val pair = (\"tree🌲\",42,true); ";
        Check(Mixed + "return pair[1];}");
        Check(Mixed + "val string t = pair[0]; if t == \"tree🌲\" && pair[2] {return 42;} return 0;}");
        DenyAny(Mixed + "val int i = 1; return pair[i];}");
        DenyAny(Mixed + "return pair[0];}");
        DenyAny(Mixed + "return pair[:].len();}");
        foreach (var t in Same)
        {
            // Each shape also mixes the spelling with plain int.
            Check($"fnc add({t} a, int b): {t} {{ return a + b; }} fnc main(): int {{ val {t} n = 40; return add(n, 2); }}");
            Check($"fnc id(a: {t}): int {{ return a; }} fnc main(): {t} {{ val n: {t} = 42; return id(n); }}");
            Check($"fnc main(): int {{ val Array<{t}> a = Array.of(10, 42, 30); return a.get(1).unwrap_or(0); }}");
            Check($"fnc pick(): Option<{t}> {{ return Some(42); }} fnc main(): int {{ return pick().unwrap_or(0); }}");
            if (OresParser.Parse($"pub fnc main(): {t} {{ return 42; }}") is not Literal { Value: 42 })
                throw new Exception("Scalar reader refused " + t);
            foreach (var binding in new[] { $"val int {t} = 42;", $"val {t} = 42;" })
                DenyAny($"{Keep}fnc main(): int {{ {binding} return keep(42); }}");
        }

        var tooBig = Keep + "fnc main(): int64 { val i64 n = 9223372036854775807; return keep(n) + 1; }";
        if (Execute(tooBig) is not OverflowException) throw new Exception("int64 must trap on overflow");

        foreach (var name in Sized)
        {
            var canonical = name.Replace("uint", "u", StringComparison.Ordinal)
                .Replace("int", "i", StringComparison.Ordinal);
            var expected = $"E_CORE_TYPE_LOWERING_UNSUPPORTED: core/primitive/{canonical} ";
            if (canonical == "i32")
            {
                Check($"{Keep}fnc main(): int {{ val {name} n = 40; return n + 2; }}");
                Check($"{Keep}fnc main(): int {{ let n: {name} = -2147483648; set n <- n + 2147483647; return n + 43; }}");
                Check($"{Keep}fnc main(): int {{ val {name} n = 2147483647; return n - 2147483605; }}");
                foreach (string bad in new[] { "2147483648", "-2147483649", "2147483647 + 1 - 1" })
                    Deny($"{Keep}fnc main(): int {{ val {name} n = {bad}; return n; }}", "E_INTEGER_RANGE");
                DenyAny($"{Keep}fnc main(): int {{ val {name} n = true; return n; }}");
                DenyAny($"{Keep}fnc main(): int {{ let {name} n = 1; set n <- 2147483648; return n; }}");
                foreach (string body in new[] {
                    $"let {name} n = 2147483647; set n <- n + 1; return n;",
                    $"val {name} n = -2147483648; return -n;",
                    $"val {name} n = -2147483648; return n - 1;",
                    $"val {name} n = 50000; return n * n;",
                    $"val {name} n = 2147483647; val x = n; return x + 1 - 1;"
                })
                    if (Execute($"{Keep}fnc main(): int {{ {body} }}") is not OverflowException)
                        throw new Exception("Missing int32 overflow for " + body);
            }
            else if (canonical != "u64")
            {
                (long low, long high) = canonical switch
                {
                    "i8" => (sbyte.MinValue, sbyte.MaxValue),
                    "i16" => (short.MinValue, short.MaxValue),
                    "u8" => (0L, byte.MaxValue),
                    "u16" => (0L, ushort.MaxValue),
                    "u32" => (0L, (long)uint.MaxValue),
                    _ => throw new Exception("Unknown tested width")
                };
                Check($"fnc step({canonical} n): {name} {{return n + 1;}} fnc main():int {{let {name} n=41; set n <- step(n); return n;}}");
                Check($"{Keep}fnc main():int {{val {name} lo={low}; val {name} hi={high}; if lo=={low} && hi=={high} {{return 42;}} return 1;}}");
                foreach (long bad in new[] { low - 1, high + 1 })
                    Deny($"{Keep}fnc main():int {{val {name} n={bad};return n;}}", "E_INTEGER_RANGE");
                foreach (string body in new[] {
                    $"val {name} n = {high}; return n + 1 - 1;",
                    $"val {name} n = {low}; return n - 1;",
                    $"val {name} n = {high}; return n * 2;"
                })
                    if (Execute($"{Keep}fnc main():int {{ {body} }}") is not OverflowException)
                        throw new Exception("Missing checked overflow for " + body);
                DenyAny($"{Keep}fnc main():int {{val {name} a=1; val i32 b=2; return a+b;}}");
            }
            else
                Deny($"{Keep}fnc main(): int {{ val {name} n = 42; return keep(42); }}", expected);
            if (canonical == "i32")
            {
                Check($"fnc step(i32 x): {name} {{ return x + 1; }} fnc main(): int {{ val {name} n = 41; return step(n); }}");
                Check($"fnc step(x: {name}): i32 {{ return x * 2; }} fnc main(): int {{ return step(21); }}");
                Deny($"fnc f(x: {name}): int {{return x;}} fnc main():int {{return f(2147483648);}}", "E_INTEGER_RANGE");
                Deny($"fnc f(): {name} {{return -2147483649;}} fnc main():int {{return f();}}", "E_INTEGER_RANGE");
                DenyAny($"fnc f(int x): {name} {{return x;}} fnc main():int {{return f(1);}}");
                if (Execute($"fnc f({name} x): i32 {{return x;}} fnc main():int {{return f(2147483647) + 1;}}") is not OverflowException)
                    throw new Exception("int32 result lost its width");
            }
            else if (canonical == "u64")
            {
                Deny($"fnc id({name} n): int {{ return 42; }} fnc main(): int {{ return 42; }}", expected);
                Deny($"fnc id(): {name} {{ return 42; }} fnc main(): int {{ return 42; }}", expected);
            }
            Deny($"{Keep}fnc main(): int {{ val int {name} = 42; return keep(42); }}", expected);
        }

        // Actor and task sources give the same program for every spelling.
        string Counter(string t) => $$"""
            define isolated actor Counter as
                state { count: {{t}} = 0; }
                pub add({{t}} amount): {{t}} using state.read, state.write {
                    return self.handle_state(critical-write |s| -> {
                        s.count = s.count + amount;
                        return s.count;
                    });
                }
            end
            """;
        string Actor(string t) => ActorIncrementSourceEmitter.EmitCSharp(
            OresParser.InspectSynchronousActorIncrement(Counter(t)));
        IReadOnlyList<IrInstruction> Task(string t) => TaskI64Source.Check(
            $"pub susp fnc main():{t} {{val Future<{t}> f = task<{t}> {{ ^ 6 * 7; }}; return await f;}}")
            .Producer.Instructions;
        foreach (var t in Same)
        {
            if (Actor(t) != Actor("int")) throw new Exception("Actor source differs for " + t);
            if (!Task(t).SequenceEqual(Task("int"))) throw new Exception("Task source differs for " + t);
        }

        // Readers with a lexer of their own.
        void Alike(string source, Func<string, string?> compile)
        {
            string? expected = compile(source);
            if (string.IsNullOrEmpty(expected)) throw new Exception("No result for " + source);
            foreach (var t in Same)
            {
                string spelled = Regex.Replace(source, @"\bint\b", t);
                if (compile(spelled) != expected) throw new Exception("Different result for " + spelled);
            }
        }
        Alike("define actor Flag as receive(ActorMail<int> amount):void { return; } reset(int n):void { return; } end",
            source => string.Join(" ", OresActorDeclarationParser.Parse(source).Actors.Single().Handlers
                .SelectMany(handler => handler.Parameters)));
        Alike("""
            define actor Worker as
              init { int seed; int step; }
              state { let int count; }
              on_start(): void {
                const data = self.take_init();
                self.handle_state(critical-write |s| -> { s.count = data.seed + data.step; });
                return;
              }
              receive(ActorMail<String> mail): void {
                self.send(self.handle_state(critical-read |s| -> s.count));
                self.end();
                return;
              }
            end
            pub async routine main(): void {
              let int step = 2;
              val left = spawn Worker() with { init { step = step; seed = 40; } };
              set step <- 9;
              val right = spawn Worker() with { init { seed = 40; step = step; } };
              await left.get_ready();
              await right.get_ready();
              left.send("go");
              right.send("go");
              val a = (await left.outputs.next()).value.unwrap();
              val b = (await right.outputs.next()).value.unwrap();
              stdio.stdout.write(a.value);
              stdio.stdout.write("|");
              stdio.stdout.write(b.value);
              await left.get_done();
              await right.get_done();
              return;
            }
            """, OresActorDeclarationParser.TryEmitStartup);
        Alike(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AwaitCounter.atto")),
            source => System.Text.Json.JsonSerializer.Serialize(OresParser.InspectActorAwait(source)));
        Alike("define durable actor Ledger as state { let int balance = -7; let bool open = true; } end",
            OresParser.EmitDurableScalarV1);
        Alike("fnc main(): Future<int> { return Future.from_task(task { return 42; }); }",
            source => OresAsyncSourceSlice.Parse(source).ToString());
        Alike("pub gen* values(): Iterator<int> { yield 20; yield 22; return; }",
            source => string.Join(",", OresGeneratorV1Compiler.Compile(source).CopyYields()));
        Alike(NominalEnumV1GuestTests.Source,
            source => Execute(OresNominalEnumV1.LowerModule(source)) is 20L ? "20" : null);

        // Nominal programs, including type aliases.
        string Nominal(string t) => OresStructuredParser.EmitOwnedNominalCSharp($$"""
            type Count = {{t}};
            define class Box as pub val {{t}} size = 1; end
            fnc add({{t}} a, Count b): {{t}} { return a + b; }
            pub fnc main(): int { let Box box = new Box(); let {{t}} n = 41; return add(n, box.size); }
            """);
        foreach (var t in Same)
            if (Nominal(t) != Nominal("int")) throw new Exception("Nominal source differs for " + t);
        foreach (var name in Sized)
            foreach (var source in new[]
            {
                $"type Count = {name}; pub fnc main(): int {{ return 0; }}",
                $"pub fnc main(): int {{ let int {name} = 1; return 0; }}",
                $"define class {name} as pub val int x = 1; end pub fnc main(): int {{ return 0; }}"
            })
            {
                try { _ = OresStructuredParser.EmitOwnedNominalCSharp(source); }
                catch (FormatException) { continue; }
                throw new Exception("Accepted " + source);
            }

        // Verified refinements read the same names.
        foreach (var t in Same)
            Check($"type Small = {t} where self >= 1 and self <= 42; fnc twice(Small n) -> {t} {{ return n + n; }} pub fnc main() -> {t} {{ return twice(21); }}");
    }

    private static VerifiedCfgModule Lower(string source) =>
        OresParser.TryLowerVerifiedRefinementModule(source)
            ?? OresStructuredCfgLowering.TryLowerProductionModule(source)
            ?? throw new Exception("No production CFG for " + source);

    private static void DenyAny(string source)
    {
        try { Lower(source); }
        catch (FormatException) { return; }
        throw new Exception("Accepted " + source);
    }

    private static void Deny(string source, string expected)
    {
        try { Lower(source); }
        catch (FormatException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        catch (FormatException ex) { throw new Exception($"Expected {expected} for {source}; got {ex.Message}"); }
        throw new Exception("Accepted " + source);
    }

    private static void Check(string source)
    {
        var result = Execute(source);
        if (result is not 42L) throw new Exception($"Wrong result {result} for {source}");
    }

    private static object? Execute(string source) => Execute(Lower(source));

    private static object? Execute(VerifiedCfgModule module)
    {
        var dir = Directory.CreateTempSubdirectory("atto-width-");
        var loader = new AssemblyLoadContext("width", isCollectible: true);
        try
        {
            string file = Path.Combine(dir.FullName, "OresGenerated.dll");
            CilEmitter.EmitLibrary(module, file);
            using var input = File.OpenRead(file);
            return loader.LoadFromStream(input).GetType("Oreslang.Generated.OresProgram", true)!
                .GetMethod("Run", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, null);
        }
        catch (TargetInvocationException ex) { return ex.InnerException; }
        finally
        {
            loader.Unload();
            dir.Delete(true);
        }
    }
}
