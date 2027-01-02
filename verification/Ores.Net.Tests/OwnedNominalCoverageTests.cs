using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ores.Net.Compiler;
using Ores.Net.Runtime;

/// <summary>Sites and hits of emit-coverage-nominal-csharp-v1.</summary>
internal static class OwnedNominalCoverageTests
{
    private const string Folder = "owned-coverage-v1", Namespace = "Oreslang.Generated.Covered";

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new Exception("Nominal coverage v1 regression: " + reason);
    }

    public static void Run()
    {
        string path = Path.Combine(AppContext.BaseDirectory, Folder, "guest.atto");
        var (code, map) = OresStructuredParser.EmitNominalCoverage(path, "src/guest.atto", new string('0', 64));
        string now = code.Replace("namespace Oreslang.Generated;", $"namespace {Namespace};", StringComparison.Ordinal);
        if (now != File.ReadAllText(Path.ChangeExtension(path, ".g.cs")))
        {
            string written = Path.Combine(Path.GetTempPath(), Folder + ".guest.g.cs");
            File.WriteAllText(written, now);
            throw new Exception("guest.g.cs is out of date; the new text is in " + written);
        }
        using var document = JsonDocument.Parse(map);
        JsonElement build = document.RootElement.GetProperty("build");
        Require(build.GetProperty("artifact_sha256").GetString() == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code))), "the map names its program");
        Require(build.GetProperty("target").GetString() == "csharp-net10.0-nominal", "target");

        // The committed program is part of this test build. guest.sites has the sites and the hits of
        // the same source with the counters of atto-source.cranelift, run with its native runtime.
        JsonElement[] sites = [.. document.RootElement.GetProperty("sites").EnumerateArray()];
        long[] before = [.. sites.Select((_, at) => CoverageCountersV1.Read(at))];
        long result = Oreslang.Generated.Covered.NominalProgram.RunAsync().GetAwaiter().GetResult();
        Require(result == 88, "the program gave " + result);
        string[] rows = [.. sites.Select((site, at) => $"{site.GetProperty("semantic_id").GetString()!["src/guest.atto::".Length..]} {site.GetProperty("kind").GetString()} " +
            $"{site.GetProperty("line").GetInt32()}:{site.GetProperty("column").GetInt32()} {CoverageCountersV1.Read(at) - before[at]}")];
        string[] expected = File.ReadAllLines(Path.ChangeExtension(path, ".sites"));
        Require(rows.SequenceEqual(expected), "sites\n" + string.Join('\n', rows.Except(expected).Select(row => "+ " + row).Concat(expected.Except(rows).Select(row => "- " + row))));

        // The index numbers the statements in the same way.
        string[] statements = [.. OresStructuredParser.NominalIndexFacts(path, "guest.atto", null, out _).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement).Where(row => row.GetProperty("kind").GetString() == "site")
            .Select(row => $"{row.GetProperty("id").GetString()} {row.GetProperty("line").GetInt32()}:{row.GetProperty("col").GetInt32()}").Order(StringComparer.Ordinal)];
        Require(statements.SequenceEqual(rows.Where(row => row.Contains("/site/", StringComparison.Ordinal))
            .Select(row => row.Split(' ') is var part ? part[0] + " " + part[2] : "").Order(StringComparer.Ordinal)), "the index has other statements");

        Refusals();
        Console.WriteLine($"PASS nominal coverage: {sites.Length} sites and their hits as in atto-source.cranelift");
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
            Refuse("import { one } from \"./one.atto\";\npub fnc main(): int { return one(); }\n", "E_COVERAGE_UNSUPPORTED: imports and modules");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
