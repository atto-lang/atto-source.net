using System.Text.Json;
using System.Text.Json.Nodes;
using Ores.Net.Compiler;

/// <summary>
/// The facts of `oresnet --check SOURCE --index FILE`. `*.cranelift.jsonl` is what
/// atto-source.cranelift writes for the same programs, without its first line.
/// </summary>
internal static class OwnedNominalIndexTests
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new Exception("Nominal index regression: " + reason);
    }

    private static string Facts(string path, string unit, out string? refusal) => OresStructuredParser.NominalIndexFacts(path, unit, null, out refusal);

    private static List<JsonObject> Rows(string facts) =>
        [.. facts.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!.AsObject())];

    // Both compilers give the same line. The other columns, the numbers of guards and sites, and
    // what is listed as missing depend on how a compiler is built.
    private static List<string> Comparable(List<JsonObject> rows)
    {
        var guards = rows.Where(row => (string?)row["kind"] == "guard")
            .ToDictionary(row => (string)row["id"]!, row => $"{row["form"]} {row["arm"]} {row["text"]}");
        string? Named(JsonNode? id) => id is null ? null : guards.GetValueOrDefault((string)id!, (string)id!);
        return [.. rows.Select(source =>
        {
            JsonObject row = source.DeepClone().AsObject();
            foreach (string name in new[] { "gaps", "coverage" }) row.Remove(name);
            // A coverage map names conditions and statements, so these are at the same place to the column.
            if ((string?)row["kind"] is not ("guard" or "site")) row.Remove("col");
            if ((string?)row["kind"] is "guard" or "site") row.Remove("id");
            foreach (string name in new[] { "guard", "parent" }) if (row.ContainsKey(name)) row[name] = Named(row[name]);
            if (row["negates"] is JsonArray negates) row["negates"] = new JsonArray([.. negates.Select(id => JsonValue.Create(Named(id)))]);
            return row.ToJsonString();
        }).Order(StringComparer.Ordinal)];
    }

    private static void SameAsCranelift(string program, params string[] onlyHere)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "nominal-index-v1"), path = Path.Combine(folder, program + ".atto");
        string facts = Facts(path, program + ".atto", out string? refusal);
        Require(refusal is null, program + ": " + refusal);
        Require(facts == Facts(path, program + ".atto", out _), program + " gives the same text twice");
        List<string> here = Comparable(Rows(facts)[1..]), there = Comparable(Rows(File.ReadAllText(Path.Combine(folder, program + ".cranelift.jsonl"))));
        foreach (string row in there) Require(here.Remove(row), $"{program}: not listed: {row}");
        Require(here.Count == onlyHere.Length && here.Zip(onlyHere.Order(StringComparer.Ordinal)).All(pair => pair.First.Contains(pair.Second, StringComparison.Ordinal)),
            $"{program}: listed by this compiler only:\n{string.Join("\n", here)}");
    }

    private static List<JsonObject> Of(List<JsonObject> rows, string kind) => [.. rows.Where(row => (string?)row["kind"] == kind)];

    private static JsonObject Function(List<JsonObject> rows, string id) => Of(rows, "function").Single(row => (string?)row["id"] == id);

    private static bool Misses(JsonObject function, string what) =>
        (string?)function["coverage"] == "partial" && function["gaps"]!.AsArray().Any(gap => (string?)gap == what);

    private static void InFolder(Dictionary<string, string> files, Action<string> check)
    {
        string root = Directory.CreateTempSubdirectory("atto-nominal-index-").FullName;
        try
        {
            files[".atto.pkg.toml"] = "[package]\nname = \"@acme.demo.app\"\nversion = \"1.0.0\"\n";
            foreach (var (name, text) in files)
            {
                string path = Path.Combine(root, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            check(root);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // A call names the file that declares what it reaches, and the unit lists the files it was checked with.
    private static void SeveralFiles() => InFolder(new()
    {
        ["src/lib/math.atto"] = "pub fnc square(int x): int { return x * x; }\n",
        ["src/sub/text.atto"] = "define module text as\n  pub fnc twice(int x): int { return x + x; }\nend\n",
        ["src/bad.atto"] = "import fnc square from \"./lib/math.atto\";\npub fnc main(): int { return true; }\n",
        ["src/gone.atto"] = "import fnc lost from \"./lost.atto\";\npub fnc main(): int { return lost(); }\n",
        ["src/main.atto"] = """
            import module text from "./sub/text.atto";
            import fnc square as sq from "./lib/math.atto";
            import module bounds from "atto.core/index_bounds";
            fnc square(int x): int { return x; }
            pub fnc main(): int {
              if bounds.valid_index(1, 3) { return 1; }
              return text.twice(sq(square(1)));
            }

            """,
    }, root =>
    {
        List<JsonObject> rows = Rows(Facts(Path.Combine(root, "src/main.atto"), "src/main.atto", out string? refusal));
        Require(refusal is null, "several files: " + refusal);
        string[] calls = [.. Of(rows, "call").Select(call => $"{call["call_kind"]} {call["callee"]}").Order(StringComparer.Ordinal)];
        Require(calls.SequenceEqual(["builtin builtin:valid_index", "call square/1", "call src/lib/math.atto::square/1", "call src/sub/text.atto::text.twice/1"]),
            "calls into other files: " + string.Join(", ", calls));
        Require(rows[0]["dependencies"]!.AsArray().Select(one => (string?)one!["unit"]).SequenceEqual(["src/lib/math.atto", "src/sub/text.atto"]),
            "the library is no dependency");

        JsonObject bad = Rows(Facts(Path.Combine(root, "src/bad.atto"), "src/bad.atto", out refusal)).Single();
        Require(refusal is not null && (string?)bad["outcome"] == "rejected" && (string?)bad["diagnostic"]!["code"] == "NET_NOMINAL_TYPE" &&
            bad["dependencies"]!.AsArray().Count == 1, "a refused source says why and what it was checked with");
        JsonObject gone = Rows(Facts(Path.Combine(root, "src/gone.atto"), "src/gone.atto", out _)).Single();
        Require(gone["dependencies"]![0] is { } missing && (string?)missing["unit"] == "src/lost.atto" && missing["sha256"] is null, "a missing file is listed");

        // Without a matching unit there is no honest name for the other files.
        JsonObject other = Rows(Facts(Path.Combine(root, "src/main.atto"), "other.atto", out _)).Single();
        Require((string?)other["diagnostic"]!["code"] == "E_INDEX_DEPENDENCY_UNVERIFIED" && !other.ContainsKey("dependencies"), "a unit that is not where the source is");
    });

    // A type has one spelling, whether the source names its module or not, and
    // a call through a contract that nothing here implements is a gap.
    private static void TypesAndContracts() => InFolder(new()
    {
        ["shapes.atto"] = """
            define module shapes as
              define pub interface Sized as
                size(): int;
              end
              define pub class Square as
                pub let int side = 2;
              end
              pub fnc square(): Square { return new Square(); }
            end

            """,
        ["main.atto"] = """
            import module shapes from "./shapes.atto";
            fnc kept<T>(T x, shapes.Square beside): Option<shapes.Square> { return None; }
            fnc wider(shapes.Square given): Option<shapes.Square> { return Some(shapes.square()); }
            fnc measure(shapes.Sized what): int { return what.size(); }
            pub fnc main(): int { return wider(shapes.square()).is_some() ? 42 : 1; }

            """,
    }, root =>
    {
        List<JsonObject> rows = Rows(Facts(Path.Combine(root, "main.atto"), "main.atto", out string? refusal));
        Require(refusal is null, "types: " + refusal);
        foreach (string id in new[] { "kept/2", "wider/1" })
            Require((string?)Function(rows, id)["ret"] == "Option<Square>", id + " gives " + Function(rows, id)["ret"]);
        foreach (string id in new[] { "kept/2#beside@0", "wider/1#given@0" })
            Require((string?)Of(rows, "binding").Single(row => (string?)row["id"] == id)["type"] == "Square", id);
        Require(!Of(rows, "call").Any(call => (string?)call["fn"] == "measure/1") && Misses(Function(rows, "measure/1"), "unresolved-calls-not-exported"), "a call that reaches nothing known");
    });

    // What is not checked or not listed is said, never left out.
    private static void Gaps() => InFolder(new()
    {
        ["main.atto"] = """
            define class Held<T> as
              val T one;
              constructor(T one) { self.one = one; }
              pub get(): T { return self.one; }
            end
            fnc same<T>(T x): T { return x; }
            fnc never<A, B>(A first, B second): B { return second; }
            fnc either<A>((fnc(A)=>bool) keep, ((fnc(A)=>bool), int) two): (fnc(A)=>A) { return (A x) => x; }
            pub fnc main(): int { return same<int>(1) + same<int>(2); }

            """,
    }, root =>
    {
        List<JsonObject> rows = Rows(Facts(Path.Combine(root, "main.atto"), "main.atto", out string? refusal));
        Require(refusal is null, "generics: " + refusal);
        const string unused = "body-of-a-generic-without-a-use-not-exported";
        foreach (string id in new[] { "Held.constructor/1", "Held.get/0", "never/2" })
            Require(Misses(Function(rows, id), unused), id + " has no checked body");
        JsonObject same = Function(rows, "same/1");
        Require(Misses(same, "only-one-instance-of-a-generic-exported") && (string?)same["ret"] == "T", "one instance under the written name");
        Require(Of(rows, "call").Count(call => (string?)call["callee"] == "same/1") == 2, "calls of a generic");
        Require((string?)Function(rows, "either/2")["ret"] == "fnc(A)=>A", "a function type in parentheses");
        Require(Of(rows, "binding").Where(row => (string?)row["fn"] == "either/2").Select(row => (string?)row["type"]).SequenceEqual(["fnc(A)=>bool", "((fnc(A)=>bool),int)"]), "parameters of a generic");
        Require((string?)Function(rows, "never/2")["ret"] == "B" && (string?)Function(rows, "main/0")["coverage"] == "full", "signatures as written");
    });

    internal static void Run()
    {
        SameAsCranelift("forms");
        // Cranelift does not list a constant in a condition, or how a channel is made.
        SameAsCranelift("calls", "\"callee\":\"builtin:Channel.new\"", "\"callee\":\"builtin:Channel.new\"", "\"field\":\"field:LIMIT\"");
        SeveralFiles();
        TypesAndContracts();
        Gaps();
        foreach (string unit in new[] { "../a.atto", "/a.atto", "a.ores", "a//b.atto", "a\\b.atto", "" })
            try
            {
                Facts(Path.Combine(AppContext.BaseDirectory, "nominal-index-v1", "forms.atto"), unit, out _);
                throw new Exception("Nominal index regression: accepted the unit " + unit);
            }
            catch (FormatException) { }
        Console.WriteLine("NET_NOMINAL_INDEX_PASS");
    }
}
