using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Ores.Net.Compiler;

/// <summary>
/// Coverage counters and call counts of a nominal program, compiled ahead of time. Every file of the
/// program has its own sites; libraries have none. While the program is written, each counter stands
/// for the file and the token of its site, because the number of a site is only known when everything
/// has been read. Everything that is inserted is marked, so what is left
/// without it must be the ordinary program.
/// </summary>
public static partial class OresStructuredParser
{
    private const char Inserts = '\u0004', Ends = '\u0005', Site = '\u0006';

    /// <summary>The program with its counters, and the atto-coverage v1 map of them.</summary>
    public static (string CSharp, string Map) EmitNominalCoverage(string path, string unit, string compilerSha256) =>
        EmitNominalCounters(path, unit, compilerSha256, calls: false);

    /// <summary>
    /// The program with three counters for each function, for calls that entered it, returned and
    /// failed, and a map of the functions. Function <c>i</c> of the map is number <c>i</c>.
    /// </summary>
    public static (string CSharp, string Map) EmitNominalCalls(string path, string unit, string compilerSha256) =>
        EmitNominalCounters(path, unit, compilerSha256, calls: true);

    private static (string CSharp, string Map) EmitNominalCounters(string path, string unit, string compilerSha256, bool calls)
    {
        if (!LogicalUnit(unit)) throw new FormatException("Invalid logical .atto unit");
        string full = Path.GetFullPath(path);
        string root = UnitRoot(full, unit, out bool named);
        // The name and the digest of each file, by the identity that the linker gives it.
        var units = new Dictionary<string, string>(StringComparer.Ordinal);
        var digests = new List<(string Unit, string Sha256)>();
        ResolvedSourceGraph graph = OresSourceModuleCompiler.LoadGraph(full, [root], ownedNominal: true, observe: (file, identity, sha256) =>
        {
            string name = file == full ? unit : Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (file != full && !named || !LogicalUnit(name)) throw new FormatException("E_COVERAGE_DEPENDENCY_UNVERIFIED: the source is not where its unit says, so the files it imports have no names");
            if (identity is null || sha256 is null) return;
            units[identity] = name;
            digests.Add((name, sha256));
        });
        // The compiler writes the callers of such an actor, so they have no place in its file.
        if (graph.EventSourcedActors.Count != 0) throw CoveragePlanV1.Unsupported("an event-sourced actor in another file");
        (string Code, string Written, IReadOnlyList<CoverageSiteV1> Sites) Read(NominalCoverage? coverage) => ReadWithLoopLoans(loans =>
        {
            var reader = new NominalSourceReader(graph.Units) { KnownLoopLoans = loans, coverage = coverage, indexUnits = units };
            if (coverage is not null) reader.indexObserver = new();
            return (reader.Emit(), reader.Ordinary, coverage?.Sites ?? []);
        });
        string ordinary = Read(null).Written;
        var (code, written, sites) = Read(new NominalCoverage(calls));
        if (written != ordinary) throw CoveragePlanV1.Inventory("counters changed the program");
        return (code, CoverageCilV1.Map(CoverageCilV1.SourceTree(digests), unit, compilerSha256, Encoding.UTF8.GetBytes(code), sites, "csharp-net10.0-nominal" + (calls ? "-calls" : "")));
    }

    private static string Marker(char kind, int scope, int token) => $"{Site}{kind}{scope}_{token}{Site}";

    private sealed class NominalCoverage(bool calls)
    {
        /// <summary>Only calls are counted, not what runs in them.</summary>
        internal bool Calls { get; } = calls;
        internal IReadOnlyList<CoverageSiteV1> Sites { get; set; } = [];
    }

    private sealed partial class NominalSourceReader
    {
        /// <summary>Null unless the program gets counters.</summary>
        internal NominalCoverage? coverage;
        /// <summary>The ordinary program, before the digests of its actors are filled in.</summary>
        internal string Ordinary { get; private set; } = "";

        // The code that the compiler writes for a protocol has no place in the source.
        private bool Counted => coverage is not null && !InProtocolCode && InProgram(currentScope.Unit.Identity);
        private string Hit(char kind, int token) => $"Ores.Net.Runtime.CoverageCountersV1.Hit({Marker(kind, currentScope.Ordinal, token)})";
        // The same as a condition that is always true.
        private string Count(char kind, int token) => $"Ores.Net.Runtime.CoverageCountersV1.Count({Marker(kind, currentScope.Ordinal, token)})";
        private string Inserted(string code) => Counted && !coverage!.Calls ? Inserts + code + Ends : "";

        // Around the body of a function. An error that leaves it counts once, whatever catches it. A
        // cancelled call neither returned nor failed.
        private void CountCall(int token)
        {
            CountLine(2, 'f', token);
            if (Counted && coverage!.Calls)
                output.Append(Inserts + $"        Ores.Net.Runtime.CallCountersV1.Entered({Marker('f', currentScope.Ordinal, token)});\n        bool __call_failed = false;\n        try {{\n" + Ends);
        }
        private void CountReturn(int token)
        {
            if (Counted && coverage!.Calls)
                output.Append(Inserts + $"        }}\n        catch (System.Exception __call_error) {{ __call_failed = true; if (__call_error is not System.OperationCanceledException) Ores.Net.Runtime.CallCountersV1.Failed({Marker('f', currentScope.Ordinal, token)}); throw; }}\n" +
                    $"        finally {{ if (!__call_failed) Ores.Net.Runtime.CallCountersV1.Returned({Marker('f', currentScope.Ordinal, token)}); }}\n" + Ends);
        }

        private void CountLine(int indentation, char kind, int token) =>
            output.Append(Inserted(new string(' ', indentation * 4) + Hit(kind, token) + ";\n"));

        // After the last arm of an `if` without `else`.
        private void CountElse(int indentation, int token) =>
            output.Append(Inserted(new string(' ', indentation * 4) + $"else {{ {Hit('e', token)}; }}\n"));

        /// <summary>Gives each counter the number of its site. Every site has a counter, and every counter a site.</summary>
        private string WithCounters(string program)
        {
            Ordinary = Regex.Replace(program, $"{Inserts}[^{Ends}]*{Ends}", "");
            if (Ordinary.AsSpan().ContainsAny(Inserts, Ends, Site)) throw CoveragePlanV1.Inventory("a counter inside another");
            var counters = new List<(string Key, string Marker, CoverageSiteV1 Site)>();
            foreach (ResolvedSourceUnit file in sourceUnits.Where(file => InProgram(file.Identity)))
            {
                var writer = new IndexWriter(file.Source, UnitOf(file.Identity));
                IndexRecords(writer, file.Identity);
                if (writer.Unread is { } unread) throw CoveragePlanV1.Unsupported($"{unread} is generic and never used, so its statements are not known");
                counters.AddRange(writer.Counters.Where(counter => !coverage!.Calls || counter.Site.Kind == "function")
                    .Select(counter => ($"{counter.Site.Unit}::{counter.Site.Key}", counter.Marker, counter.Site)));
            }
            counters.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
            if (counters.Count > CoverageCilV1.MaxSites) throw CoveragePlanV1.Unsupported("more than 65,536 sites");
            if (coverage!.Calls && counters.Count > 512) throw new FormatException("E_PROFILE_UNSUPPORTED: more than 512 functions");
            var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int at = 0; at < counters.Count; at++)
            {
                if (at > 0 && counters[at].Key == counters[at - 1].Key) throw CoveragePlanV1.Inventory("two sites are " + counters[at].Key);
                numbers.Add(counters[at].Marker, at);
            }
            var placed = new HashSet<int>();
            program = Regex.Replace(program, $"{Site}[a-z][0-9]+_[0-9]+{Site}", found =>
            {
                if (!numbers.TryGetValue(found.Value, out int number)) throw CoveragePlanV1.Inventory("a counter without a site: " + found.Value.Trim(Site));
                placed.Add(number);
                return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            });
            for (int at = 0; at < counters.Count; at++)
                if (!placed.Contains(at)) throw CoveragePlanV1.Inventory("no counter for " + counters[at].Key);
            coverage.Sites = [.. counters.Select(counter => counter.Site)];
            return program.Replace(Inserts.ToString(), "", StringComparison.Ordinal).Replace(Ends.ToString(), "", StringComparison.Ordinal);
        }
    }
}
