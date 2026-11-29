using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ores.Net.Compiler;

internal static class StaticFactsV0Tests
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new Exception("Static facts v0 regression: " + reason);
    }

    private static void Reject(Func<string> emit, string reason)
    {
        try { _ = emit(); }
        catch (FormatException) { return; }
        throw new Exception("Static facts unexpectedly accepted " + reason);
    }

    private static JsonElement Root(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    public static void Run()
    {
        const string chain = "fnc increment(int input): int { return input + 1; }\nfnc twice(int input): int { return input + input; }\nfnc main(): int { return twice(increment(10)); }\n";
        var ssa = SsaEvidenceV1.Emit(chain, "src/日本😀.atto");
        var ssaRoot = Root(ssa);
        Require(ssaRoot.GetProperty("schema").GetString()=="atto-ssa-evidence-v1", "SSA schema");
        Require(ssaRoot.GetProperty("source_sha256").GetString()==
            "0f1e58f6498709a43f27e086211ab9cf9290ea8b01ec2c7678326669c1472ea6", "SSA source digest");
        Require(ssaRoot.GetProperty("unit").GetString()=="src/日本😀.atto" && ssa.Contains("日本😀"), "literal UTF8 unit");
        var methods = ssaRoot.GetProperty("functions").EnumerateArray().ToArray();
        Require(methods.Select(m=>m.GetProperty("id").GetString()).SequenceEqual(new[]{"increment/1","twice/1","main/0"}), "SSA declaration inventory");
        Require(methods[0].GetProperty("blocks")[0].GetProperty("ops").EnumerateArray().Any(o=>
            o.GetProperty("op").GetString()=="checked_add"), "checked arithmetic retained");
        var calls = methods[2].GetProperty("blocks").EnumerateArray().SelectMany(b=>b.GetProperty("ops").EnumerateArray())
            .Where(o=>o.GetProperty("op").GetString()=="call").ToArray();
        Require(calls.Length==2 && calls[0].GetProperty("callee").GetString()=="increment/1" &&
            calls[1].GetProperty("callee").GetString()=="twice/1" &&
            calls[1].GetProperty("args")[0].GetString()==calls[0].GetProperty("id").GetString(), "nested call def-use");
        Require(ssa==SsaEvidenceV1.Emit(chain,"src/日本😀.atto"), "deterministic SSA");
        const string loopSsa = "fnc main():int{let bool go=true;let int i=0;while go {go=false;i=i+1;}return i;}";
        var loopBlocks = Root(SsaEvidenceV1.Emit(loopSsa,"main.atto")).GetProperty("functions")[0].GetProperty("blocks");
        Require(loopBlocks.GetArrayLength()>1, "loop CFG blocks");
        Require(loopBlocks.EnumerateArray().SelectMany(b=>b.GetProperty("phis").EnumerateArray())
            .Any(p=>p.GetProperty("inputs").GetArrayLength()>=2), "loop-carried phi inputs");
        foreach (string bad in new[]{"fnc main():int{return missing;}","fnc main():int{return 1/2;}"})
            Reject(()=>SsaEvidenceV1.Emit(bad,"main.atto"), "unsupported SSA source");
        foreach (string bad in new[]{"../main.atto","main.ores","a//main.atto","a\uD800.atto"})
            Reject(()=>SsaEvidenceV1.Emit(chain,bad), "unsupported SSA logical unit");
        var facts = IndexDeclarationsV1.Emit(chain, "src/scalar_chain.atto");
        var rows = facts.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Root).ToArray();
        Require(rows.Length == 6, "facts-v1 inventory");
        Require(rows[0].GetProperty("source_sha256").GetString() ==
            "0f1e58f6498709a43f27e086211ab9cf9290ea8b01ec2c7678326669c1472ea6", "portable source digest");
        Require(rows.Where(r=>r.GetProperty("kind").GetString()=="function")
            .Select(r=>r.GetProperty("id").GetString()).SequenceEqual(new[]{"increment/1","twice/1","main/0"}), "portable function identities");
        Require(rows.Where(r=>r.GetProperty("kind").GetString()=="binding")
            .Select(r=>r.GetProperty("id").GetString()).SequenceEqual(new[]{"increment/1#input@0","twice/1#input@0"}), "portable parameter identities");
        Require(rows.Where(r=>r.GetProperty("kind").GetString()=="function")
            .All(r=>r.GetProperty("coverage").GetString()=="partial"), "no invented body facts");
        Require(facts == IndexDeclarationsV1.Emit(chain,"src/scalar_chain.atto"), "deterministic facts-v1");
        foreach (var path in new[]{"src/é.atto","src/模块.atto","src/a b.atto","src/a\"b.atto",new string('é',509)+".atto",new string('é',510)+".atto","src/no_suffix","main.ores","src/日本😀",new string('x',4096)})
            Require(Root(IndexDeclarationsV1.Emit(chain,path).Split('\n')[0]).GetProperty("unit").GetString()==path, "lossless logical identity");
        foreach (var path in new[]{"../main.atto","/main.atto","a//main.atto","a:b.atto","a\\b.atto","","src/.","src/..","a\u0085.atto","a\uD800.atto"})
            Reject(()=>IndexDeclarationsV1.Emit(chain,path),"invalid logical unit");
        foreach (var bad in new[]{"fnc main():int{return unbound;}","fnc main():int{return true;}",
            "fnc hidden():int{return missing;} fnc main():int{return 0;}",
            "use namespace example; fnc main():int{return 0;}",
            "suspends fnc main():int{return 0;}"})
            Reject(()=>IndexDeclarationsV1.Emit(bad,"main.atto"),"unsupported or invalid declaration profile");

        const string scalar = "fnc main():int{return 2+3*4;}";
        var canonical = StaticFactsV0Exporter.IndexFactsV1(scalar, "src/main.atto");
        var mainRows = canonical.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Root).ToArray();
        Require(mainRows.Length == 2 && mainRows[0].GetProperty("schema").GetString() == "atto-index-facts-v1",
            "canonical declaration stream");
        Require(mainRows[0].GetProperty("source_sha256").GetString() ==
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scalar))).ToLowerInvariant(),
            "canonical source byte digest");
        Require(mainRows[1].GetProperty("id").GetString() == "main/0" &&
            mainRows[1].GetProperty("ret").GetString() == "int" &&
            mainRows[1].GetProperty("coverage").GetString() == "partial" &&
            mainRows[1].GetProperty("line").GetInt32() == 0, "partial declaration only");
        Require(canonical == StaticFactsV0Exporter.IndexFactsV1(scalar, "src/main.atto"),
            "deterministic JSONL");
        foreach (string invalid in new[] { "../x.atto", "/x.atto", "src//x.atto", "a:b.atto",
            "src\\x.atto", "", "src/.", "src/..", "x\u0085.atto", "\ud800.atto" })
            Reject(() => StaticFactsV0Exporter.IndexFactsV1(scalar, invalid), "invalid unit");
        Require(StaticFactsV0Exporter.ValidIndexUnit("src/日本😀.atto"), "literal Unicode unit");
        Require(StaticFactsV0Exporter.ValidIndexUnit(new string('a', 4096)), "long logical identity");
        foreach (string key in new[] { "x.ores", "src/no_suffix", "src/日本😀", new string('é', 510) + ".atto" })
            Require(Root(StaticFactsV0Exporter.IndexFactsV1(scalar, key).Split('\n')[0]).GetProperty("unit").GetString() == key, "lossless logical unit");
        Reject(() => StaticFactsV0Exporter.IndexFactsV1("fnc main():int{return unbound;}", "x.atto"),
            "invalid typed source");
        Reject(() => StaticFactsV0Exporter.IndexFactsV1("fnc main():int{return 0;} fnc other():int{return 1;}", "x.atto"),
            "hidden extra declaration");
        // Both checked entry points agree on the shared declaration profile.
        var broadMain = IndexDeclarationsV1.Emit(scalar, "src/main.atto").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Root).ToArray();
        Require(broadMain.Length == 2 && broadMain[1].GetRawText() == mainRows[1].GetRawText(),
            "verified scalar and structured CFG declaration projection agree");
        foreach (var key in new[] {"src/日本😀", "src/a b.atto", "main.ores"})
            Require(Root(IndexDeclarationsV1.Emit(scalar,key).Split('\n')[0]).GetProperty("unit").GetString() ==
                Root(StaticFactsV0Exporter.IndexFactsV1(scalar,key).Split('\n')[0]).GetProperty("unit").GetString(),
                "shared logical unit identity");
        string first = StaticFactsV0Exporter.FromCompiledScalarSource(scalar);
        string second = StaticFactsV0Exporter.FromCompiledScalarSource(scalar);
        Require(first == second, "production scalar export deterministic");
        var root = Root(first);
        Require(root.GetProperty("version").GetString() == "ores-static-facts/v0",
            "shared schema version");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scalar)))
            .ToLowerInvariant();
        Require(root.GetProperty("unit").GetString() == "sha256:" + hash,
            "exact Unicode UTF8 source identity");
        Require(root.GetProperty("procedures").GetArrayLength() == 1 &&
            root.GetProperty("procedures")[0].GetProperty("id").GetString() ==
            "__root__.main/0", "canonical Java/Rust procedure identity");
        Require(root.GetProperty("procedures")[0].GetProperty("loops").GetArrayLength() == 0,
            "shipping scalar frontend does not claim control flow");
        foreach (string name in new[] {
            "edges", "taint_sources", "flows", "sinks", "permission_checks"
        })
            Require(root.GetProperty(name).GetArrayLength() == 0,
                "scalar importer-compatible empty " + name);

        Require(StaticFactsV0Exporter.FromCompiledScalarSource(scalar + "\n") != first,
            "different source bytes cannot reuse fact identity");
        Reject(() => StaticFactsV0Exporter.FromCompiledScalarSource(
            "fnc main():int{return unbound;}"), "unverified name binding");
        Reject(() => StaticFactsV0Exporter.FromCompiledScalarSource(
            "fnc main():int{while true {} return 1;}"), "loops in production subset");
        Reject(() => StaticFactsV0Exporter.FromCompiledScalarSource(
            "fnc main():int{return 1 |> helper;}"), "unlowered pipelines");

        const string structured = """
            fnc main(): int {
                let int i = 0;
                while i < 10 {
                    i = i + 1;
                }
                return i;
            }
            """;
        var tree = Root(StaticFactsV0Exporter.FromStructuredSource(structured));
        var loops = tree.GetProperty("procedures")[0].GetProperty("loops");
        Require(loops.GetArrayLength() == 1 &&
            loops[0].GetProperty("id").GetString() == "L1" &&
            loops[0].GetProperty("exit").GetString() == "unknown" &&
            loops[0].GetProperty("safepoint").GetBoolean() == false,
            "typed while loop has unknown termination and no certified safepoint");
        Require(tree.GetProperty("edges").GetArrayLength() == 0,
            "structured subset never invents call effects");
        Require(tree.GetProperty("unit").GetString() ==
            "sha256:" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(structured))).ToLowerInvariant(),
            "structured path uses exact source text identity");

        var tooManyLoops = new StringBuilder("fnc main():int{\n");
        for (int i = 0; i < 257; i++) tooManyLoops.Append("while true { }\n");
        tooManyLoops.Append("return 0;}");
        Reject(() => StaticFactsV0Exporter.FromStructuredSource(tooManyLoops.ToString()),
            "downstream 256-loop budget");

        Reject(() => StaticFactsV0Exporter.FromStructuredSource(
            "fnc main():int{let bool go=true;while go { go = 1; } return 0;}"),
            "wrong-type assignment");
        Reject(() => StaticFactsV0Exporter.FromStructuredSource(
            "fnc main():int{return side_effect();}"),
            "unknown callable");
        // Structured CLI supports bounded helpers, but advisory facts v0
        // cannot describe their procedures or call edges. Never claim the
        // source has only main just because helpers are not referenced.
        Reject(() => StaticFactsV0Exporter.FromStructuredSource(
            "fnc unused(int x):int{return x+1;}fnc main():int{return 0;}"),
            "hidden uncalled helper declaration");
        Reject(() => StaticFactsV0Exporter.FromStructuredSource(
            "fnc inc(int x):int{return x+1;}fnc main():int{return inc(41);}"),
            "hidden admitted helper call");
        Reject(() => StaticFactsV0Exporter.FromStructuredSource(
            "fnc main():int{return 0;}\nfnc evil():int{return 1;}"),
            "hidden trailing function");
        Reject(() => StaticFactsV0Exporter.FromStructuredSource(
            "\uFEFFfnc main():int{return 0;}"), "BOM source identity mismatch");
        Reject(() => StaticFactsV0Exporter.FromStructuredSource(
            "fnc main():int{return 0;}\0"), "NUL source");
        Reject(() => StaticFactsV0Exporter.FromCompiledScalarSource(
            new string(' ', 1_048_577)), "excessive source bytes");
    }
}
