using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ores.Net.Compiler;

/// <summary>Sites of emit-coverage-nominal-csharp-v1. ci/test-nominal-coverage.sh runs the program and compares its hits.</summary>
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

        Refusals();
        Console.WriteLine($"PASS nominal coverage: {sites.Length} sites as in atto-source.cranelift");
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
            File.WriteAllText(Path.Combine(root, "one.atto"), "pub fnc one(): int { return 1; }\n");
            Refuse("import fnc one from \"./one.atto\";\npub fnc main(): int { return one(); }\n", "E_COVERAGE_UNSUPPORTED: imports and modules");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
