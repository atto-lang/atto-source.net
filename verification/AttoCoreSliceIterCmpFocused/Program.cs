using System.Security.Cryptography;
using System.Numerics;
using System.Text;
using Mono.Cecil;
using Ores.Net.Compiler;

internal static class AttoCoreSliceIterCmpFocused
{
    private static int assertions;

    private static void Check(bool condition, string context)
    {
        if (!condition) throw new InvalidOperationException("CORE_SIC_CIL: " + context);
        assertions++;
    }

    private static void Reject(Func<SourceModuleCompilation> badSource, string context)
    {
        try
        {
            _ = badSource();
        }
        catch (Exception e) when (e is FormatException or IOException)
        {
            assertions++;
            return;
        }
        throw new InvalidOperationException("CORE_SIC_CIL: import was not rejected: " + context);
    }

    private static MethodDefinition Helper(TypeDefinition program, string unit, string name)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes("@atto.core/" + unit + ".atto\0" + name)));
        return program.Methods.Single(method => method.Name == "helper_m_" + digest);
    }

    private static void BoundaryCases(TypeDefinition program)
    {
        var sliceRange = Helper(program, "slice", "valid_range");
        var sliceIndex = Helper(program, "slice", "valid_index");
        var split = Helper(program, "slice", "can_split_at");
        var iterRange = Helper(program, "iter", "valid_range");
        var next = Helper(program, "iter", "next_index_or_negative_one");
        var back = Helper(program, "iter", "next_back_index_or_negative_one");
        var advance = Helper(program, "iter", "advance_cursor_or_negative_one");
        long[] values = [long.MinValue, -1, 0, 1, 2, long.MaxValue - 1, long.MaxValue];
        bool Fits(long start, long count, long limit) =>
            start >= 0 && count >= 0 && limit >= 0 && (BigInteger)start + count <= limit;
        foreach (long start in values)
        foreach (long count in values)
        {
            bool index = start >= 0 && start < count;
            Check(CfgCilTestInterpreter.Evaluate(sliceIndex, [start, count]) == (index ? 1 : 0),
                $"index {start}, {count}");
            bool splitAt = start >= 0 && count >= 0 && count <= start;
            Check(CfgCilTestInterpreter.Evaluate(split, [start, count]) == (splitAt ? 1 : 0),
                $"split {start}, {count}");
            foreach (long limit in values)
            {
                bool valid = Fits(start, count, limit);
                long expectedAdvance = valid ? start + count : -1;
                Check(CfgCilTestInterpreter.Evaluate(sliceRange, [start, count, limit]) == (valid ? 1 : 0),
                    $"slice range {start}, {count}, {limit}");
                Check(CfgCilTestInterpreter.Evaluate(iterRange, [start, count, limit]) == (valid ? 1 : 0),
                    $"iter range {start}, {count}, {limit}");
                Check(CfgCilTestInterpreter.Evaluate(advance, [limit, start, count]) == expectedAdvance,
                    $"advance {limit}, {start}, {count}");
                foreach (long consumed in values)
                {
                    bool visit = valid && consumed >= 0 && consumed < count;
                    long expectedNext = visit ? start + consumed : -1;
                    long expectedBack = visit ? start + (count - 1 - consumed) : -1;
                    Check(CfgCilTestInterpreter.Evaluate(next, [start, count, consumed, limit]) == expectedNext,
                        $"next {start}, {count}, {consumed}, {limit}");
                    Check(CfgCilTestInterpreter.Evaluate(back, [start, count, consumed, limit]) == expectedBack,
                        $"back {start}, {count}, {consumed}, {limit}");
                }
            }
        }
    }

    private static int Main()
    {
        string root = Path.Combine(Path.GetTempPath(),
            "atto-core-sic-focused-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string sourcePath = Path.Combine("core", "tests", "slice_iter_cmp_smoke.atto");
            string originalSource = File.ReadAllText(sourcePath);
            string entryPath = Path.Combine(root, "main.atto");
            File.WriteAllText(entryPath, originalSource);
            SourceModuleCompilation compiled =
                OresSourceModuleCompiler.Compile(entryPath, new[] { root });
            Check(compiled.Sources.Count == 5,
                "entry, three compatibility modules and one shared bounds source");
            foreach (string stem in new[] { "slice", "iter", "cmp", "index_bounds" })
            {
                string identity = "@atto.core/" + stem + ".atto";
                var matches = compiled.Sources.Where(x => x.Path == identity).ToArray();
                Check(matches.Length == 1, identity + " canonical unique identity");
                string sourceDirectory = stem switch
                {
                    "cmp" => Path.Combine("library", "core"),
                    "index_bounds" => Path.Combine("stdlib", "core"),
                    _ => Path.Combine("library", "atto.core")
                };
                byte[] bytes = File.ReadAllBytes(Path.Combine(sourceDirectory, stem + ".atto"));
                string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                Check(matches[0].Sha256 == digest, identity + " pinned source SHA-256");
            }

            string dll = Path.Combine(root, "AttoCoreSliceIterCmpFocused.dll");
            CilEmitter.EmitLibrary(compiled.Module, dll);
            using (var assembly = AssemblyDefinition.ReadAssembly(dll))
            {
                var type = assembly.MainModule.Types.Single(t => t.Name == "OresProgram");
                var main = type.Methods.Single(m => m.Name == "Run");
                Check(CfgCilTestInterpreter.Evaluate(main) == 42,
                    "real compiler-owned Atto slice/iter/cmp CIL guest returns 42");
                BoundaryCases(type);
            }

            foreach (string unsafePath in new[]
                { "atto.core/../slice", "atto.core/slice.ores",
                  "atto.core/missing", "atto.core//iter" })
            {
                string tampered = originalSource.Replace("atto.core/slice", unsafePath,
                    StringComparison.Ordinal);
                Check(!string.Equals(originalSource, tampered, StringComparison.Ordinal),
                    "negative source actually changed");
                File.WriteAllText(entryPath, tampered);
                Reject(() => OresSourceModuleCompiler.Compile(entryPath, new[] { root }),
                    unsafePath + " must fail closed");
            }
            Console.WriteLine("ATTO_NET_CORE_SIC_VERIFIED_CIL_EXECUTION=TRUE");
            Console.WriteLine("ATTO_NET_CORE_SIC_ASSERTIONS=" + assertions);
            return 0;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
