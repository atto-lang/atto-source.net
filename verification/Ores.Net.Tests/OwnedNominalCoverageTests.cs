using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ores.Net.Compiler;
using Ores.Net.Runtime;

/// <summary>
/// Sites of emit-coverage-nominal-csharp-v1 and functions of emit-profile-nominal-csharp-v1. ci/test-nominal-coverage.sh
/// and ci/test-nominal-calls.sh run the programs and compare the counts.
/// </summary>
internal static class OwnedNominalCoverageTests
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new Exception("Nominal coverage v1 regression: " + reason);
    }

    public static void Run()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "owned-coverage-v1", "guest.atto");
        var (code, map) = OresStructuredParser.EmitNominalCoverage(path, "src/guest.atto", new string('0', 64));
        using var document = JsonDocument.Parse(map);
        JsonElement build = document.RootElement.GetProperty("build");
        Require(build.GetProperty("artifact_sha256").GetString() == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code))), "the map names its program");
        Require(build.GetProperty("target").GetString() == "csharp-net10.0-nominal", "target");

        // guest.sites has the sites and the hits of the same source with the counters of
        // atto-source.cranelift, run with its native runtime.
        JsonElement[] sites = [.. document.RootElement.GetProperty("sites").EnumerateArray()];
        string[] rows = [.. sites.Select(site => $"{site.GetProperty("semantic_id").GetString()!["src/guest.atto::".Length..]} {site.GetProperty("kind").GetString()} " +
            $"{site.GetProperty("line").GetInt32()}:{site.GetProperty("column").GetInt32()}")];
        string[] expected = [.. File.ReadAllLines(Path.ChangeExtension(path, ".sites")).Select(row => row[..row.LastIndexOf(' ')])];
        Require(rows.SequenceEqual(expected), "sites\n" + string.Join('\n', rows.Except(expected).Select(row => "+ " + row).Concat(expected.Except(rows).Select(row => "- " + row))));

        for (int at = 0; at < sites.Length; at++)
            Require(code.Contains($"CoverageCountersV1.Hit({at})", StringComparison.Ordinal) || code.Contains($"CoverageCountersV1.Count({at})", StringComparison.Ordinal), "no counter " + at);

        // The index numbers the statements in the same way.
        string[] statements = [.. OresStructuredParser.NominalIndexFacts(path, "guest.atto", null, out _).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement).Where(row => row.GetProperty("kind").GetString() == "site")
            .Select(row => $"{row.GetProperty("id").GetString()} {row.GetProperty("line").GetInt32()}:{row.GetProperty("col").GetInt32()}").Order(StringComparer.Ordinal)];
        Require(statements.SequenceEqual(rows.Where(row => row.Contains("/site/", StringComparison.Ordinal))
            .Select(row => row.Split(' ') is var part ? part[0] + " " + part[2] : "").Order(StringComparer.Ordinal)), "the index has other statements");

        Calls(path, rows);
        Files();
        Refusals();
        Console.WriteLine($"PASS nominal coverage: {sites.Length} sites as in atto-source.cranelift");
    }

    private static string[] Rows(JsonElement map) => [.. map.GetProperty("sites").EnumerateArray().Select(site =>
    {
        string id = site.GetProperty("semantic_id").GetString()!;
        Require(id.StartsWith(site.GetProperty("file").GetString() + "::", StringComparison.Ordinal), id);
        return $"{id} {site.GetProperty("kind").GetString()} {site.GetProperty("line").GetInt32()}:{site.GetProperty("column").GetInt32()}";
    })];

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Every file of a program has its own sites, also when two have a function of the same name.
    private static void Files()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "owned-coverage-v1", "files"), main = Path.Combine(root, "main.atto");
        string[] expected = [.. File.ReadAllLines(root + ".sites").Select(row => row[..row.LastIndexOf(' ')])];
        using var covered = JsonDocument.Parse(OresStructuredParser.EmitNominalCoverage(main, "main.atto", new string('0', 64)).Map);
        Require(Rows(covered.RootElement).SequenceEqual(expected), "sites of three files\n" + string.Join('\n', Rows(covered.RootElement)));
        using var called = JsonDocument.Parse(OresStructuredParser.EmitNominalCalls(main, "main.atto", new string('0', 64)).Map);
        Require(Rows(called.RootElement).SequenceEqual(expected.Where(row => row.Contains(" function ", StringComparison.Ordinal))), "functions of three files");

        // What sha256sum prints for the files, sorted by name, and the digest of that.
        string listed = string.Concat(new[] { "lib/util.atto", "main.atto", "other/more.atto" }.Select(unit => $"{Sha256(File.ReadAllText(Path.Combine(root, unit)))}  {unit}\n"));
        foreach (var map in new[] { covered, called })
            Require(map.RootElement.GetProperty("build").GetProperty("source_tree").GetString() == "sha256:" + Sha256(listed), "source_tree of three files");

        foreach (string unit in new[] { "lib/util.atto", "main.atto", "other/more.atto" })
        {
            string[] statements = [.. OresStructuredParser.NominalIndexFacts(Path.Combine(root, unit), unit, null, out _).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement).Where(row => row.GetProperty("kind").GetString() == "site")
                .Select(row => $"{unit}::{row.GetProperty("id").GetString()} region {row.GetProperty("line").GetInt32()}:{row.GetProperty("col").GetInt32()}").Order(StringComparer.Ordinal)];
            Require(statements.SequenceEqual(expected.Where(row => row.StartsWith(unit + "::", StringComparison.Ordinal) && row.Contains("/site/", StringComparison.Ordinal))), "the index of " + unit + " has other statements");
        }
    }

    private static void Calls(string path, string[] rows)
    {
        var (code, map) = OresStructuredParser.EmitNominalCalls(path, "src/guest.atto", new string('0', 64));
        using var document = JsonDocument.Parse(map);
        string[] functions = [.. document.RootElement.GetProperty("sites").EnumerateArray().Select(site => $"{site.GetProperty("symbol").GetString()} function {site.GetProperty("line").GetInt32()}:{site.GetProperty("column").GetInt32()}")];
        Require(functions.SequenceEqual(rows.Where(row => row.Split(' ')[1] == "function")), "the functions are those of coverage");
        Require(!code.Contains("CoverageCountersV1", StringComparison.Ordinal), "call counts have no other counters");
        for (int at = 0; at < functions.Length; at++)
            foreach (string count in new[] { "Entered", "Returned", "Failed" })
                Require(code.Contains($"CallCountersV1.{count}({at})", StringComparison.Ordinal), $"{count} {functions[at]}");

        // CALL_COUNTS_V1 of atto-profiler. No other test uses these three counters.
        CallCountersV1.Entered(CallCountersV1.MaxFunctions - 1);
        CallCountersV1.Entered(CallCountersV1.MaxFunctions - 1);
        CallCountersV1.Returned(CallCountersV1.MaxFunctions - 1);
        CallCountersV1.Failed(CallCountersV1.MaxFunctions - 1);
        byte[] frame = CallCountersV1.Snapshot(CallCountersV1.MaxFunctions, 7);
        Require(frame.Length == 24 + 20 * 512 && Convert.ToHexString(frame, 0, 24) == "4154544F43433031" + "00020000" + "00000000" + "0700000000000000", "frame header");
        Require(Convert.ToHexString(frame, frame.Length - 20, 20) == "00020000" + "02000000" + "01000000" + "01000000" + "00000000", "frame row");

        // Other threads can still run when a program exits. Each end has its start, also in a snapshot taken then.
        const int Busy = CallCountersV1.MaxFunctions - 2;
        using var stop = new CancellationTokenSource();
        var calls = Task.Run(() => { while (!stop.IsCancellationRequested) { CallCountersV1.Entered(Busy); CallCountersV1.Returned(Busy); } });
        bool ordered = true;
        for (int at = 0; at < 200_000 && ordered; at++)
        {
            var (entered, returned, failed) = CallCountersV1.Read(Busy);
            ordered = entered >= returned + failed;
        }
        stop.Cancel();
        calls.Wait();
        Require(ordered, "a call ended before it started");
    }

    private static void Refusals()
    {
        string root = Directory.CreateTempSubdirectory("atto-nominal-coverage-").FullName;
        try
        {
            string file = Path.Combine(root, "p.atto");
            void Refuse(string source, string message)
            {
                File.WriteAllText(file, source);
                try { OresStructuredParser.EmitNominalCoverage(file, "p.atto", new string('0', 64)); }
                catch (FormatException error) { Require(error.Message.Contains(message, StringComparison.Ordinal), $"{source}\n{error.Message}"); return; }
                throw new Exception("Nominal coverage v1 regression: accepted " + source);
            }
            Refuse("fnc same<T>(T value): T { return value; }\npub fnc main(): int { return 0; }\n", "E_COVERAGE_UNSUPPORTED: same/1 is generic and never used");
            Refuse("pub fnc main(): int { return missing(); }\n", "NET_NOMINAL_NAME");
            File.WriteAllText(file, string.Concat(Enumerable.Range(0, 512).Select(at => $"fnc f{at}(): int {{ return {at}; }}\n")) + "pub fnc main(): int { return f1(); }\n");
            try { OresStructuredParser.EmitNominalCalls(file, "p.atto", new string('0', 64)); throw new Exception("Nominal coverage v1 regression: accepted 513 functions"); }
            catch (FormatException error) { Require(error.Message == "E_PROFILE_UNSUPPORTED: more than 512 functions", error.Message); }
            // The functions of a module, and of a library that is imported.
            string[] Sites(string source)
            {
                File.WriteAllText(file, source);
                using var map = JsonDocument.Parse(OresStructuredParser.EmitNominalCoverage(file, "p.atto", new string('0', 64)).Map);
                return [.. Rows(map.RootElement).Where(row => !row.Contains("/coverage/", StringComparison.Ordinal))];
            }
            string module = "define module m as\n  pub fnc one(int n): int { if n > 0 { return n; } return 1; }\n  pub fnc same<T>(T value): T { return value; }\nend\n";
            string[] found = Sites(module + "pub fnc main(): int { return m.one(3) + m.same<int>(0); }\n"), known =
            [
                "p.atto::m.one/1 function 2:11", "p.atto::m.one/1/g0 branch 2:34", "p.atto::m.one/1/site/0 region 2:29", "p.atto::m.one/1/site/1 region 2:40",
                "p.atto::m.one/1/site/2 region 2:52", "p.atto::m.same/1 function 3:11", "p.atto::m.same/1/site/0 region 3:33", "p.atto::main/0 function 5:9", "p.atto::main/0/site/0 region 5:23",
            ];
            Require(found.SequenceEqual(known), "a module\n" + string.Join('\n', found));
            Refuse(module + "pub fnc main(): int { return m.one(3); }\n", "E_COVERAGE_UNSUPPORTED: m.same/1 is generic and never used");
            Require(OresStructuredParser.NominalIndexFacts(file, "p.atto", null, out _).Contains("\"id\":\"m.same/1\"", StringComparison.Ordinal), "the index has a generic function of a module without a use");
            found = Sites("import class Deque from \"atto.alloc/deque\";\npub fnc main(): int {\n  let mut Deque d = new Deque(4);\n  return 0;\n}\n");
            Require(found.SequenceEqual(["p.atto::main/0 function 2:9", "p.atto::main/0/site/0 region 3:3", "p.atto::main/0/site/1 region 4:3"]), "a library has no sites\n" + string.Join('\n', found));

            File.WriteAllText(Path.Combine(root, "one.atto"), "pub fnc one(): int { return 1; }\n");
            File.WriteAllText(file, "import fnc one from \"./one.atto\";\npub fnc main(): int { return one(); }\n");
            try { OresStructuredParser.EmitNominalCoverage(file, "other/p.atto", new string('0', 64)); throw new Exception("Nominal coverage v1 regression: a file without a name"); }
            catch (FormatException error) { Require(error.Message.StartsWith("E_COVERAGE_DEPENDENCY_UNVERIFIED", StringComparison.Ordinal), error.Message); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
