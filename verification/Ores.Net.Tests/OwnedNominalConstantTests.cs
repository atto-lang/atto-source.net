using Ores.Net.Compiler;

/// <summary><c>define const int limit = 5;</c> in a file or a module, and its imports (atto-spec
/// language/file-module-const-v1.md). The programs of fixtures/constants-v1 and env-v1 also run.</summary>
internal static class OwnedNominalConstantTests
{
    private static readonly (string Source, string Error)[] Wrong =
    [
        ("""define const int a = if false then 1 else 9223372036854775807 + 1 fi; pub fnc main(): int { return a; }""", "E_CONST_OVERFLOW"),
        ("""define const int a = if true then 1 else "x" fi; pub fnc main(): int { return a; }""", "E_CONST_TYPE"),
        ("""define const int a = if false && 1 then 1 else 2 fi; pub fnc main(): int { return a; }""", "E_CONST_TYPE"),
        ("""define const int a = -(-9223372036854775807 - 1); pub fnc main(): int { return a; }""", "E_CONST_OVERFLOW"),
        ("""define const int a = b; define const int b = a + 1; pub fnc main(): int { return 1; }""", "E_CONST_CYCLE"),
        ("""define const int a = a; pub fnc main(): int { return 1; }""", "E_CONST_CYCLE"),
        ("""define const int a = 9223372036854775808; pub fnc main(): int { return 1; }""", "E_CONST_OVERFLOW"),
        ("""define const int a = 1 <<< 64; pub fnc main(): int { return 1; }""", "E_CONST_OVERFLOW"),
        ("""define const int a = "x"; pub fnc main(): int { return 1; }""", "E_CONST_TYPE"),
        ("""define const int a = 1 / 2; pub fnc main(): int { return 1; }""", "E_CONST_TYPE"),
        ("""define const String a = 1 + "x"; pub fnc main(): int { return 1; }""", "E_CONST_TYPE"),
        ("""define const Array<int> a = [1]; pub fnc main(): int { return 1; }""", "E_CONST"),
        ("""fnc f(): int { return 1; } define const int a = f(); pub fnc main(): int { return a; }""", "E_CONST:"),
        ("""define const String a = std.env.read_env(); pub fnc main(): int { return 1; }""", "E_CONST: read_env takes the name of one"),
        ("""define const String a = std.env.read_env(7); pub fnc main(): int { return 1; }""", "E_CONST_TYPE"),
        ("""define const String a = std.env.other("A"); pub fnc main(): int { return 1; }""", "E_CONST:"),
        ("""define const int a = missing; pub fnc main(): int { return 1; }""", "E_UNBOUND"),
        ("""define const int a = 1; define const int a = 2; pub fnc main(): int { return a; }""", "E_DUPLICATE"),
        ("""define const int a = 1; fnc a(): int { return 2; } pub fnc main(): int { return a; }""", "E_DUPLICATE"),
        ("""define const int A = 1; define class A as val int x = 1; end pub fnc main(): int { return A; }""", "E_DUPLICATE"),
        ("""define const int a = 1; pub fnc main(): int { set a <- 2; return a; }""", "E_ASSIGN_CONST"),
        ("""define const int a = 1; pub fnc main(): int { a++; return a; }""", "E_ASSIGN_CONST"),
        ("""define const int a = 1; pub fnc main(): int { a += 1; return a; }""", "E_ASSIGN_CONST"),
        ("""define const int a = 1; pub fnc main(): int { return a(); }""", "is not a function"),
        ("""define const mut int a = 1; pub fnc main(): int { return a; }""", "E_GLOBAL_MUTABLE"),
        ("""define const int a; pub fnc main(): int { return 1; }""", "expected"),
        ("""let int a = 1; pub fnc main(): int { return 1; }""", "E_GLOBAL_MUTABLE"),
        ("""val int a = 1; pub fnc main(): int { return 1; }""", "E_GLOBAL_MUTABLE"),
        ("""
            define module Limits as
            define const int low = 2;
            end
            pub fnc main(): int { return Limits.low; }
            """, "E_PRIVATE"),
        ("""define const int foo as os.read_env("ATTO_PORT"); pub fnc main(): int { return foo; }""", "E_CONST_TYPE"),
        ("""define const string k as os.read_env("K"); define const string v = os.read_env(k); pub fnc main(): int { return 1; }""", "E_CONST"),
    ];

    private const string Limits = """
        define pub const int most = 20;
        define const int shared = 2;
        internal define const int own = 3;
        define pub const String name = "limits";
        define pub const string host = std.env.read_env("APP_HOST");
        pub fnc size(): int { return own; }
        """;

    private static readonly (string Source, string Error)[] WrongImports =
    [
        ("""
            import const own from "./deep/limits.atto";
            pub fnc main(): int { return own; }
            """, "E_PRIVATE"),
        ("""
            import namespace l from "./deep/limits.atto";
            pub fnc main(): int { return l.own; }
            """, "E_PRIVATE"),
        ("""
            import const size from "./deep/limits.atto";
            pub fnc main(): int { return 1; }
            """, "E_IMPORT_KIND"),
        ("""
            import fnc most from "./deep/limits.atto";
            pub fnc main(): int { return 1; }
            """, "E_IMPORT_KIND"),
        ("""
            import class most from "./deep/limits.atto";
            pub fnc main(): int { return 1; }
            """, "E_IMPORT_KIND"),
        ("""
            import const none from "./deep/limits.atto";
            pub fnc main(): int { return 1; }
            """, "E_UNBOUND"),
        ("""
            import const most as a, shared as a from "./deep/limits.atto";
            pub fnc main(): int { return a; }
            """, "duplicate import"),
        ("""
            import const most from "./deep/limits.atto";
            pub fnc main(): int { set most <- 1; return most; }
            """, "E_ASSIGN_CONST"),
        ("""
            import const most from "./deep/limits.atto";
            define const int most = 1; pub fnc main(): int { return most; }
            """, "E_DUPLICATE"),
        ("""
            import namespace l from "./deep/limits.atto";
            pub fnc main(): int { set l.most <- 1; return 1; }
            """, "E_ASSIGN_CONST"),
        ("""
            import const host from "./deep/limits.atto";
            define const string url = host + "/"; pub fnc main(): int { return 1; }
            """, "E_CONST: host has its value when the program starts"),
        ("""import const shared from "./deep/limits.atto"; pub fnc main(): int { return shared; }""", "E_PRIVATE"),
    ];

    // What main returns, as the compiler writes it.
    private static readonly (string Source, string Value)[] Values =
    [
        ("define const int five = 5; define const int ten as five * 2; pub fnc main(): int { return ten; }", "return 10L;"),
        ("define const int low = -5; pub fnc main(): int { return low; }", "return (-5L);"),
        ("define const int low = -9223372036854775808; pub fnc main(): int { return low; }", "return long.MinValue;"),
        ("define const double half = 1 / 2; fnc f(): double { return half; } pub fnc main(): int { return 1; }", "return (0.5D);"),
        ("define const double inf = 1 / 0; fnc f(): double { return inf; } pub fnc main(): int { return 1; }", "return double.PositiveInfinity;"),
        ("define const string a = \"x\\\"y\" + \"z\"; fnc f(): string { return a; } pub fnc main(): int { return 1; }", "return \"x\\u0022yz\";"),
        ("define const host = os.read_env(\"HOST\"); fnc f(): string { return host; } pub fnc main(): int { return 1; }", "SourceProcessLaunch.ReadConstant(\"HOST\");"),
    ];

    private static readonly (string Source, string Value)[] Imports =
    [
        ("import const most, shared as two from \"./limits.atto\"; pub fnc main(): int { return two; }", "return 2L;"),
        ("import namespace l from \"./limits.atto\"; define const int more = l.most + l.shared; pub fnc main(): int { return more; }", "return 22L;"),
        ("import consts most, name from \"./deep/limits.atto\"; pub fnc main(): int { return most; }", "return 20L;"),
        ("import const host as h from \"./deep/limits.atto\"; pub fnc main(): int { return h.length; }", "SourceProcessLaunch.ReadConstant(\"APP_HOST\")"),
    ];

    internal static void Run()
    {
        var failures = new List<string>();
        string folder = Directory.CreateTempSubdirectory("atto-net-constants-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "deep"));
            File.WriteAllText(Path.Combine(folder, "limits.atto"), Limits);
            File.WriteAllText(Path.Combine(folder, "deep", "limits.atto"), Limits);
            foreach (var (source, expected) in Values.Concat(Imports))
                if (Compile(source, out string code) is { } error) failures.Add($"{error} for {source}");
                else if (!code.Contains(expected, StringComparison.Ordinal)) failures.Add($"missing `{expected}` for {source}");
            foreach (var (source, expected) in Wrong.Concat(WrongImports))
                if (Compile(source, out _) is not { } error) failures.Add("accepted: " + source);
                else if (!error.Contains(expected, StringComparison.Ordinal)) failures.Add($"expected {expected}, got {error} for {source}");
        }
        finally { Directory.Delete(folder, recursive: true); }
        if (failures.Count != 0) throw new Exception(string.Join("\n---\n", failures));
        Console.WriteLine($"PASS .NET constants values={Values.Length + Imports.Length} refused={Wrong.Length + WrongImports.Length}");

        string? Compile(string source, out string code)
        {
            string main = Path.Combine(folder, "main.atto");
            File.WriteAllText(main, source);
            code = "";
            try { code = OresStructuredParser.EmitOwnedNominalModules(main, [folder]).CSharp; return null; }
            catch (FormatException error) { return error.Message; }
        }
    }
}
