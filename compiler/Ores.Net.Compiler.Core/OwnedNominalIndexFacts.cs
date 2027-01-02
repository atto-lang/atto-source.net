using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ores.Net.Compiler;

/// <summary>
/// The facts of <c>oresnet --check SOURCE --index FILE</c>: what the checker of the ordinary
/// compiler resolved in one source file, in the format of atto-index.rs, docs/FACTS_V1.md.
/// A function lists in its gaps what is not exported.
/// </summary>
public static partial class OresStructuredParser
{
    public const string NominalIndexVersion = "net-nominal-sites-v1";

    /// <summary>
    /// The facts of a source file. A source that the compiler refuses gives a unit that says
    /// why, and <paramref name="refusal"/> is the whole message.
    /// </summary>
    public static string NominalIndexFacts(string path, string unit, string? revision, out string? refusal)
    {
        if (!LogicalUnit(unit)) throw new FormatException("Invalid logical .atto unit");
        byte[] bytes = File.ReadAllBytes(path);
        string source = Encoding.UTF8.GetString(bytes);
        var reads = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        JsonObject Header(string outcome, JsonObject? diagnostic)
        {
            var header = new JsonObject
            {
                ["kind"] = "unit", ["schema"] = "atto-index-facts-v1", ["unit"] = unit,
                ["source_sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                ["compiler"] = "atto-source.net", ["compiler_version"] = NominalIndexVersion, ["compiler_git_sha"] = revision,
                ["outcome"] = outcome, ["diagnostic"] = diagnostic, ["precision"] = "start-pos",
                ["lines"] = source.Split('\n').Length - (source.EndsWith('\n') ? 1 : 0),
            };
            if (reads.Count != 0)
                header["dependencies"] = new JsonArray([.. reads.Select(read => new JsonObject { ["unit"] = read.Key, ["sha256"] = read.Value })]);
            return header;
        }
        try
        {
            string full = Path.GetFullPath(path), root = UnitRoot(full, unit, out bool named);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            ResolvedSourceGraph graph = OresSourceModuleCompiler.LoadGraph(full, [root], ownedNominal: true, observe: (file, identity, sha256) =>
            {
                if (file == full) return;
                // Without a matching unit there is no honest name for another file.
                string other = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                if (!named || !LogicalUnit(other)) throw new FormatException("E_INDEX_DEPENDENCY_UNVERIFIED: the source is not where --index-unit says, so the files it imports have no names");
                reads[other] = sha256;
                if (identity is not null) files[identity] = other;
            });
            string body = ReadWithLoopLoans(loans =>
            {
                var reader = new NominalSourceReader(graph.Units) { KnownLoopLoans = loans, indexObserver = new(), indexUnits = files };
                reader.Emit(allowLibrary: true);
                return reader.IndexRecords(source, unit, root);
            });
            refusal = null;
            return Header("accepted", null).ToJsonString(IndexJson) + "\n" + body;
        }
        catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException)
        {
            refusal = error.Message;
            // `NET_NOMINAL_STATE: 0/a.atto: E_STATE: text` is E_STATE.
            string code = "E_INDEX_SOURCE", message = error.Message;
            while (message.Split(": ", 2) is [var first, var rest] && !first.Contains(' ') &&
                (first.StartsWith("E_", StringComparison.Ordinal) || first.StartsWith("NET_", StringComparison.Ordinal) || first.EndsWith(".atto", StringComparison.Ordinal)))
            {
                if (!first.EndsWith(".atto", StringComparison.Ordinal)) code = first;
                message = rest;
            }
            return Header("rejected", new JsonObject { ["code"] = code, ["message"] = message }).ToJsonString(IndexJson) + "\n";
        }
    }

    private static readonly JsonSerializerOptions IndexJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static bool LogicalUnit(string unit) => unit.EndsWith(".atto", StringComparison.Ordinal) && unit.Length is > 5 and <= 1024 &&
        unit.Split('/').All(part => part.Length != 0 && part is not ("." or "..")) && !unit.Any(c => char.IsControl(c) || c is '\\' or ':');

    // The folder that units are named from, if the source is where its unit says.
    private static string UnitRoot(string full, string unit, out bool named)
    {
        string local = unit.Replace('/', Path.DirectorySeparatorChar);
        string folder = Path.GetDirectoryName(full)!;
        named = full.EndsWith(Path.DirectorySeparatorChar + local, StringComparison.Ordinal);
        return named ? full[..^(local.Length + 1)] : folder;
    }

    private sealed partial class NominalSourceReader
    {
        // Where the next name is declared, if that is not where it stands.
        private int declaredAt = -1, declaredName, memberDot = -1;
        private (int Head, int From, int End)? destructured;

        // The name of each imported file below the root, by the identity that the linker gives it.
        internal IReadOnlyDictionary<string, string> indexUnits = new Dictionary<string, string>();
        private string UnitOf(string identity) => indexUnits[FileOf(identity)];
        private bool InEntryFile(string identity) => FileOf(identity) == entryScope.Unit.Identity;
        // A file below the root, so not a library.
        private bool InProgram(string identity) => indexUnits.ContainsKey(FileOf(identity));
        private static string FileOf(string identity) => identity.Split('#')[0];
        private string ModulePrefix(string identity) => sourceByIdentity.TryGetValue(identity, out SourceScope? scope) && scope.ModuleName is { } module ? module + "."
            : identity.IndexOf('#') is var at and >= 0 ? identity[(at + 1)..] + "." : "";

        private string IndexType(NominalType type) => type switch
        {
            { Argument: null } when classes.TryGetValue(type.Name, out Class? generic) && generic.TypeArguments is { } given && instanceOf.ContainsKey(type.Name) =>
                $"{IndexClass(type.Name)}<{string.Join(",", given.Values.Select(IndexType))}>",
            { Enum: true } or { OwningEnum: true } when EnumOf(type) is { TypeArguments: { } given } declared =>
                $"{EnumLabel(declared)}<{string.Join(",", given.Values.Select(IndexType))}>",
            { Name: "String", Argument: null } => "string",
            { ActorReference: true } => $"ActorRef<{PlainName(type.Name["ActorRef:".Length..])}>",
            { Name: "$SendAck" } => "SendAck",
            { Name: "$SendError" } => "SendError",
            { Sendable: true } => $"Sendable<{IndexType(type with { Arity = 0 })}>",
            { Function: true } => $"{(type.Suspends ? "susp " : "")}fnc({string.Join(",", ParameterTypes(type).Select(IndexType))})=>{IndexType(type.Argument!)}",
            { IsTuple: true } => $"({string.Join(",", type.Elements.Select(IndexType))})",
            { Name: "Union" } => $"{IndexType(type.Argument!)}|{IndexType(type.Error!)}",
            { Name: CreatedThread or StartedThread } => $"{type.Name[1..]}<{IndexType(type.Argument!)}>",
            { Name: "TaskFuture" } => $"Future<{IndexType(type.Argument!)}>",
            { Enum: true } or { OwningEnum: true } or { EnumCase: true } => PlainName(type.Name[(type.Name.IndexOf(':') + 1)..]),
            { Error: { } error } => $"{type.Name}<{IndexType(type.Argument!)},{IndexType(error)}>",
            { Argument: { } argument } => $"{type.Name}<{IndexType(argument)}>",
            _ => IndexClass(type.Name),
        };

        // `Counter$Running` is the handle of a conversation that is in the state Running.
        private static string Readable(string name) => name.Replace(Mark, '$');
        private string IndexClass(string owner) => classes.TryGetValue(owner, out Class? row) && row.RowOf is { } whole ? IndexClass(whole) : Readable(PlainName(instanceOf.GetValueOrDefault(owner, owner)));
        private string IndexOwner(Method target) => target.Owner is { } owner ? IndexClass(owner) : target.ActorKey is { } key ? PlainName(key) : "";

        // The name as the source writes it.
        private string IndexName(Method target)
        {
            if (target.Constructor) return "constructor";
            string name = Written(target.Name);
            if (target.ActorKey is { } key && "actor_" + PlainName(key) + "_" is var prefix && name.StartsWith(prefix, StringComparison.Ordinal))
            {
                name = name[prefix.Length..];
                if (target.ActorHelper && name.StartsWith("helper_", StringComparison.Ordinal)) name = name["helper_".Length..];
            }
            return target.TypeArguments is null ? name : genericNames.GetValueOrDefault(name, name);
        }

        // `Counter.receive/1`, without the file that declares it.
        private string IndexKey(Method target)
        {
            string owner = IndexOwner(target), name = IndexName(target);
            return $"{ModulePrefix(target.Unit)}{(owner.Length == 0 ? "" : owner + ".")}{name}/{target.Parameters.Count - (IsExtension(target) ? 1 : 0)}";
        }

        private void BeginIndex(Method declaration)
        {
            if (indexObserver is not { } observer) return;
            declaredAt = -1;
            destructured = null;
            if (!(coverage is null ? InEntryFile(declaration.Unit) : InProgram(declaration.Unit)) || InProtocolCode) { observer.End(index); return; }
            string name = IndexName(declaration);
            int at = index;
            while (at > 0 && (tokens[at].Text != name || tokens[at + 1].Text is not ("(" or "<"))) at--;
            if (at == 0) at = index;
            if (declaration.Constructor && tokens[at - 1].Text == "pub") at--;
            observer.Begin(declaration, declaration.Unit, IndexKey(declaration), at, index);
            if (declaration.TypeArguments is not null || declaration.Owner is { } owner && instanceOf.ContainsKey(owner)) observer.Gap(IndexObserver.Instances);
            if (selfBinding is not null) observer.Hide(selfBinding);
        }

        private void DeclareInIndex(Binding binding, bool parameter)
        {
            IndexObserver observer = indexObserver!;
            int at = declaredAt;
            declaredAt = -1;
            if (observer.Now is not { } body) return;
            // The mail that the compiler passes to a helper, and the state in `handle_state`.
            if (binding.Name == "_actor_mail" || classes.TryGetValue(binding.Type.Name, out Class? state) && state.ActorState)
            {
                observer.Hide(binding);
                return;
            }
            if (parameter)
            {
                int place = body.Locals.Count;
                observer.Declare(binding, IndexType(binding.Type.Name == "ActorMail" ? binding.Type.Argument! : binding.Type),
                    binding.Type.Name == "ActorMail" ? "mail" : IsExtension((Method)body.Method) && place == 0 ? "self" : "param", place - 1_000_000, body.At, false, place - 1_000_000);
                return;
            }
            int token = at;
            if (destructured is { } tuple && at < 0)
            {
                at = tuple.Head;
                token = tokens.FindIndex(at, found => found.Text == binding.Name);
                observer.Declare(binding, IndexType(binding.Type), "local", token, at, binding.Mutable, index);
                observer.Initialize(binding, at, tuple.From, tuple.End, lends: false, part: true);
                return;
            }
            if (at >= 0) token = tokens.FindIndex(at, found => found.Text == binding.Name);
            else
            {
                token = Math.Min(index, tokens.Count - 1);
                while (token > body.Start && tokens[token].Text != binding.Name) token--;
                at = token;
            }
            observer.Declare(binding, IndexType(binding.Type), "local", token, at, binding.Mutable, index);
        }

        private void MemberInIndex(Value receiver, int dot)
        {
            memberDot = dot;
            if (Current.Text is "." or "::") indexObserver!.Member(dot, receiver.Type == Text ? "String" : IndexType(receiver.Type).Split('<')[0]);
        }

        private string? IndexField(Class owner, string member)
        {
            if (localActors.Values.FirstOrDefault(actor => actor.State == owner) is { } actor)
                return InEntryFile(actor.Unit) ? $"field:{ModulePrefix(actor.Unit)}{PlainName(actor.Key)}.{member}" : null;
            return InEntryFile(owner.Unit) ? $"field:{ModulePrefix(owner.Unit)}{IndexClass(owner.Name)}.{member}" : null;
        }

        private void FieldInIndex(Value receiver, Class owner, string member, int dot)
        {
            bool own = receiver.Path.Length == 0 && receiver.Binding is { } root &&
                (root == selfBinding || indexObserver!.Now?.Hidden.Contains(root) == true);
            indexObserver!.Field(dot, IndexField(owner, member), own);
        }

        private void ConstantInIndex(Constant constant, int from, int end)
        {
            bool here = InEntryFile(constant.Scope.Unit.Identity);
            if (!here) indexObserver!.Gap("constants-and-function-names-not-exported");
            else indexObserver!.Field(end - 1, $"field:{ModulePrefix(constant.Scope.Unit.Identity)}{constant.Name}", own: true);
        }

        private bool Library(Method target) => target.Unit.StartsWith('@');

        // The key as the facts of this file write it.
        private string IndexTarget(Method target) => Library(target) ? Written(target.Name).Split('<')[0]
            : InEntryFile(target.Unit) ? IndexKey(target) : UnitOf(target.Unit) + "::" + IndexKey(target);

        private void TargetInIndex(Method target, string kind = "call")
        {
            if (Current.Text != "(") return;
            bool extension = IsExtension(target);
            // `spawn` of an actor with a protocol calls a function that the compiler writes.
            if (target.Name.IndexOf(Mark) is var mark and > 0 && target.Name.EndsWith($"{Mark}{Mark}start", StringComparison.Ordinal))
            {
                string file = InEntryFile(target.Unit) ? "" : UnitOf(target.Unit) + "::";
                indexObserver!.Target(index, new IndexObserver.Call("spawn", $"{file}actor:{ModulePrefix(target.Unit)}{PlainName(target.Name[..mark])}", [], false, false));
                return;
            }
            var reached = new IndexObserver.Call(kind, Readable(IndexTarget(target)),
                [.. target.Parameters.Skip(extension ? 1 : 0).Select(parameter => parameter.Name)], target.Suspend, Library(target));
            if (target.Owner is { } owner && classes.TryGetValue(owner, out Class? contract) && contract.Interface)
            {
                string[] any = [.. classes.Values.Where(type => !type.Interface && ContractsOf(type).Any(known => known.Name == owner))
                    .SelectMany(type => type.Methods.GetValueOrDefault(target.Name) ?? [])
                    .Where(method => !method.Static && method.Parameters.Count == target.Parameters.Count && !Library(method)).Select(IndexTarget).Distinct()];
                // What it reaches is in files that this program does not have.
                if (any.Length == 0) { indexObserver!.Target(index, reached with { Kind = IndexObserver.Unresolved }); return; }
                reached = any.Length == 1 ? reached with { Target = any[0] } : reached with { Any = any };
            }
            indexObserver!.Target(index, reached);
        }

        private void SpawnInIndex(LocalActor actor)
        {
            string file = InEntryFile(actor.Unit) ? "" : UnitOf(actor.Unit) + "::";
            indexObserver!.Target(index, new IndexObserver.Call("spawn", $"{file}actor:{ModulePrefix(actor.Unit)}{PlainName(actor.Key)}", [], false, false));
        }

        private void ValueInIndex(Method target) => indexObserver!.Value(index - 1, IndexTarget(target), Library(target));

        private void FillInIndex(Class owner, IReadOnlyList<Parameter> parameters) =>
            indexObserver!.Fill(index, [.. parameters.Select(parameter => IndexField(owner, parameter.Name))]);

        // The type of each parameter and the result, as a generic declaration has them: `T` and not `int`.
        private static (List<(string Type, string Name)> Parameters, string Result) Signature(List<Token> source, int name)
        {
            string Joined(int from, int to)
            {
                while (from < to && source[from].Text is "rebind" or "mut" or "borrow!" or "take!") from++;
                // A function type may stand in parentheses; with a comma it is a tuple.
                if (to - from > 2 && source[from].Text == "(" && source[from + 1].Text is "fnc" or "susp")
                {
                    int depth = 0, at = from;
                    for (; at < to; at++)
                    {
                        depth += source[at].Text is "(" or "<" ? 1 : source[at].Text is ")" or ">" ? -1 : 0;
                        if (depth == 0 || depth == 1 && source[at].Text == ",") break;
                    }
                    if (at == to - 1) (from, to) = (from + 1, to - 1);
                }
                // `shapes.Square` is `Square`, as for every other type.
                return string.Concat(Enumerable.Range(from, Math.Max(to - from, 0)).Where(at => source[at].Text != "." && source[at + 1].Text != ".")
                    .Select(at => source[at].Text is "susp" ? "susp " : source[at].Text));
            }
            int open = name + 1;
            if (source[open].Text == "<")
                for (int depth = 0; ; open++)
                    if (source[open].Text == "<") depth++;
                    else if (source[open].Text == ">" && --depth == 0) { open++; break; }
            List<(string, string)> parameters = [.. Slices(source, open, signature: true).Select(formal => TypeOfFormal(source, formal))
                .Where(formal => formal.Name != "self").Select(formal => (Joined(formal.From, formal.To), formal.Name))];
            int close = open, nested = 0;
            do nested += source[close].Text is "(" ? 1 : source[close].Text is ")" ? -1 : 0; while (nested != 0 && ++close < source.Count);
            if (source[close + 1].Text is not (":" or "->")) return (parameters, "void");
            int end = close + 2;
            for (int depth = 0; source[end].Text.Length != 0 && (depth > 0 || source[end].Text is not ("{" or "using" or "throws" or "where" or "is" or ";" or "=" or "with")); end++)
                depth += source[end].Text is "(" or "<" ? 1 : source[end].Text is ")" or ">" ? -1 : 0;
            return (parameters, Joined(close + 2, end));
        }

        /// <summary>The generic declarations of a file that the program does not use, so nothing checked them.</summary>
        private IEnumerable<(string Key, string Owner, int Name, bool Suspend, List<Token> Tokens)> UnusedGenerics(string file, HashSet<(string, int)> known)
        {
            foreach (var (name, template) in templates.SelectMany(pair => pair.Value.Overloads.Append((Name: pair.Key, Template: pair.Value)))
                .Concat(classes.SelectMany(type => type.Value.GenericMethods.SelectMany(generic => generic.Value.Select(one => (Name: generic.Key, Template: one))))))
            {
                if (FileOf(template.Scope.Unit.Identity) != file || template.Kind != TemplateKind.Function) continue;
                List<Token> source = template.Scope.Tokens;
                int at = template.Body;
                while (at > 0 && (!PlainName(name).StartsWith(source[at].Text, StringComparison.Ordinal) || source[at + 1].Text != "<")) at--;
                string owner = template.Owner is { } type ? IndexClass(type.Name) : "", written = source[at].Text;
                if (at > 0 && !known.Contains((template.Scope.Unit.Identity, at)))
                    yield return ($"{ModulePrefix(template.Scope.Unit.Identity)}{(owner.Length == 0 ? "" : owner + ".")}{written}", owner.Length == 0 ? "top" : "class:" + owner, at, template.Suspend, source);
            }
            foreach (var (name, template) in templates)
            {
                if (FileOf(template.Scope.Unit.Identity) != file || template.Kind != TemplateKind.Class ||
                    instanceOf.Values.Contains(name)) continue;
                List<Token> source = template.Scope.Tokens;
                string owner = PlainName(name), prefix = ModulePrefix(template.Scope.Unit.Identity);
                int depth = 0;
                for (int at = template.Body; source[at].Text.Length != 0 && depth >= 0; at++)
                {
                    string word = source[at].Text;
                    if (depth == 0 && word == "end") break;
                    depth += word is "(" or "{" or "[" ? 1 : word is ")" or "}" or "]" ? -1 : 0;
                    if (depth != 0 || word is not [var first, ..] || !(char.IsAsciiLetter(first) || first == '_') || source[at - 1].Text is "new" or "." or "=" ||
                        source[at + 1].Text is not ("(" or "<") || BodyAfter(source, at) is not { } open) continue;
                    bool suspends = source[(at - 3)..at].Any(token => token.Text == "susp");
                    yield return ($"{prefix}{owner}.{word}", "class:" + owner, at, suspends, source);
                    at = open - 1;
                }
            }
        }

        // The brace that begins the body of a method whose name is at `name`, or null if it is no method.
        private static int? BodyAfter(List<Token> source, int name)
        {
            int depth = 0;
            for (int at = name + 1; source[at].Text.Length != 0; at++)
            {
                string word = source[at].Text;
                if (depth == 0 && word == "{") return at;
                if (depth == 0 && word is ";" or "=" or "end") return null;
                depth += word is "(" or "<" ? 1 : word is ")" or ">" ? -1 : 0;
            }
            return null;
        }

        /// <summary>One record a line for everything that was read in the entry file.</summary>
        internal string IndexRecords(string source, string unit, string root) => IndexRecords(new IndexWriter(source, unit), entryScope.Unit.Identity);

        private string IndexRecords(IndexWriter writer, string file)
        {
            IndexObserver.Body[] bodies = [.. indexObserver!.Bodies.Where(body => FileOf(((Method)body.Method).Unit) == file)];
            foreach (IndexObserver.Body body in bodies.OrderBy(body => sourceByIdentity[((Method)body.Method).Unit].Tokens[body.At].Offset))
            {
                var method = (Method)body.Method;
                writer.Function(body, sourceByIdentity[method.Unit], method.Owner is { } owner ? "class:" + IndexClass(owner)
                    : method.ActorKey is { } key ? "actor:" + PlainName(key) : "top",
                    IndexType(method.Result), method.Suspend, selfBinding: method is { Owner: { } known, Static: false } ? IndexClass(known)
                    // `mtd (self: Counter) add()` outside the actor names its receiver.
                    : method.ActorHelper && sourceByIdentity[method.Unit].Tokens[body.At - 1].Text == ")" ? PlainName(method.ActorKey!) : null);
            }
            var checkedAt = bodies.Select(body => (((Method)body.Method).Unit, body.At)).ToHashSet();
            foreach (var (key, owner, name, suspend, tokens) in UnusedGenerics(file, checkedAt))
                writer.Declaration(key, owner, name, suspend, tokens);
            return writer.Text;
        }

        /// <summary>Writes the records of functions from what the observer has.</summary>
        private sealed class IndexWriter
        {
            private readonly StringBuilder output = new();
            private readonly string unit, entry;
            private readonly int[] lines;
            private readonly string source;
            internal string Text => output.ToString();
            /// <summary>What counts in each function, by the marker of its counter.</summary>
            internal List<(string Marker, CoverageSiteV1 Site)> Counters { get; } = [];
            /// <summary>The first declaration whose statements are not known.</summary>
            internal string? Unread { get; private set; }

            internal IndexWriter(string source, string unit)
            {
                (this.source, this.unit, entry) = (source, unit, "");
                lines = [0, .. Enumerable.Range(0, source.Length).Where(at => source[at] == '\n').Select(at => at + 1)];
            }

            private (int Line, int Column) Position(int offset)
            {
                int line = Array.BinarySearch(lines, offset);
                if (line < 0) line = ~line - 1;
                int column = 1;
                for (int at = lines[line]; at < offset; at++) if (!char.IsLowSurrogate(source[at])) column++;
                return (line + 1, column);
            }

            private void Record(JsonObject record) => output.Append(record.ToJsonString(IndexJson)).Append('\n');
            private static JsonArray List(IEnumerable<string> items) => new([.. items.Select(item => JsonValue.Create(item))]);

            private static readonly HashSet<string> NotCalled = new(StringComparer.Ordinal)
            {
                "if", "elif", "while", "for", "match", "return", "catch", "in", "of", "over", "then", "else", "do", "and", "or", "not", "await", "take!",
                "borrow!", "copy!", "copy!!", "share!", "trap!", "throw!", "raise!", "panic!", "mut", "set", "is", "on", "when", "ifnot", "unless", "writech", "readch",
                "val", "let", "const", "fnc", "susp", "nb", "task", "defer", "eq", "neq", "xor", "pipe",
            };
            private static readonly HashSet<string> Heads = new(StringComparer.Ordinal)
            {
                "stdio", "process", "Integer", "Array", "String", "string", "Bytes", "thread", "Tuple", "http", "network", "Future", "Channel", "ActorTargets", "ActorSlot",
            };

            internal void Declaration(string name, string owner, int at, bool suspends, List<Token> tokens)
            {
                (var parameters, string result) = Signature(tokens, at);
                (int line, int column) = Position(tokens[at].Offset);
                int last = at;
                if (BodyAfter(tokens, at) is { } open)
                    for (int depth = 0; tokens[last = open].Text.Length != 0; open++)
                        if (tokens[open].Text == "{") depth++;
                        else if (tokens[open].Text == "}" && --depth == 0) { last = open - 1; break; }
                string id = $"{name}/{parameters.Count}";
                Unread ??= id;
                Record(new JsonObject
                {
                    ["kind"] = "function", ["id"] = id, ["qname"] = name, ["arity"] = parameters.Count, ["owner"] = owner, ["ret"] = result, ["suspends"] = suspends,
                    ["line"] = line, ["col"] = column, ["end_line"] = Position(tokens[last].Offset).Line, ["coverage"] = "partial", ["gaps"] = List([IndexObserver.Unused]), ["rejected"] = null,
                });
                void Binding(string name, string type, string role, int? index) => Record(new JsonObject
                {
                    ["kind"] = "binding", ["id"] = $"{id}#{name}@0", ["fn"] = id, ["name"] = name, ["type"] = type,
                    ["mutable"] = false, ["role"] = role, ["param_index"] = index, ["line"] = line, ["col"] = column,
                });
                if (owner != "top" && !tokens[(at - 3)..at].Any(token => token.Text == "static")) Binding("self", owner["class:".Length..], "self", null);
                for (int index = 0; index < parameters.Count; index++) Binding(parameters[index].Name, parameters[index].Type, "param", index);
            }

            internal void Function(IndexObserver.Body body, SourceScope scope, string owner, string result, bool suspends, string? selfBinding)
            {
                List<Token> tokens = scope.Tokens;
                string id = body.Key;
                // An instance of a generic declaration: its signature is what the source has.
                var written = body.Gaps.Contains(IndexObserver.Instances) ? Signature(tokens, body.At) : default;
                if (written.Parameters is not null) result = written.Result.Length == 0 ? result : written.Result;
                string Name(int token) => tokens[token].Text;
                bool Word(int token) => token >= 0 && Name(token) is [var first, ..] && (char.IsAsciiLetter(first) || first == '_');
                void At(JsonObject record, int token)
                {
                    (int line, int column) = Position(tokens[token].Offset);
                    (record["line"], record["col"]) = (line, column);
                }

                // Names, in the order they are declared.
                var keys = new Dictionary<int, string>();
                var declared = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var local in body.Locals.Values.OrderBy(local => local.Order))
                {
                    int ordinal = declared.GetValueOrDefault(local.Name);
                    declared[local.Name] = ordinal + 1;
                    keys[local.Token] = $"{id}#{local.Name}@{ordinal}";
                }
                string Key(IndexObserver.Place place) => place.Field ?? keys[place.Local];

                var guards = body.Guards.Values.OrderBy(guard => guard.Body).ToList();
                var numbers = guards.Select((guard, number) => (guard.Body, number)).ToDictionary(pair => pair.Body, pair => pair.number);
                int? Innermost(int token, int except = -1)
                {
                    int? found = null;
                    for (int at = 0; at < guards.Count; at++)
                        if (at != except && guards[at].Body <= token && token < guards[at].End &&
                            (found is not { } inner || guards[inner].Body <= guards[at].Body)) found = at;
                    // The name that a loop over a list gives each element belongs to the loop.
                    if (body.Locals.ContainsKey(token))
                        for (int at = 0; at < guards.Count; at++)
                            if (guards[at].Form == "for-in" && guards[at].At < token && token < guards[at].From) found = at;
                    return found;
                }
                string? Guard(int token) => Innermost(token) is { } number ? $"{id}/g{number}" : null;

                bool Within(int token, int from, int to) => from <= token && token < to;
                IEnumerable<IndexObserver.Place> Reads(int from, int to)
                {
                    var inside = body.Inside.Where(range => from <= range.Key && range.Value <= to).ToList();
                    var lambdas = body.Lambdas.Where(range => from <= range.Key && range.Value <= to).ToList();
                    foreach (var (token, use) in body.Uses)
                        if (Within(token, from, to) && use.Read && !inside.Any(range => Within(token, range.Key, range.Value)) &&
                            !lambdas.Any(range => Within(token, range.Key, range.Value) &&
                                (use.Place.Field is not null || Within(use.Place.Local, range.Key, range.Value))))
                            yield return use.Place;
                }
                List<string> Names(int from, int to) => [.. Reads(from, to).Where(place => place.Field is null).Select(Key).Distinct()];
                List<string> Fields(int from, int to) => [.. Reads(from, to).Where(place => place.Own).Select(Key).Distinct()];
                bool Counts(int from, int to, int first, int last) => last <= to && !body.Inside.Concat(body.Lambdas).Any(range =>
                    from <= range.Key && range.Value <= to && range.Key <= first && last <= range.Value);
                int Close(int open)
                {
                    int depth = 0;
                    for (int at = open; Name(at).Length != 0; at++)
                        if (Name(at) is "(" or "[" or "{") depth++;
                        else if (Name(at) is ")" or "]" or "}" && --depth == 0) return at;
                    return open;
                }
                int Open(int close)
                {
                    int depth = 0;
                    for (int at = close; at > 0; at--)
                        if (Name(at) is ")" or "]" or "}") depth++;
                        else if (Name(at) is "(" or "[" or "{" && --depth == 0) return at;
                    return close;
                }
                // The name before the parenthesis of a call, over type arguments.
                int Called(int open)
                {
                    int at = open - 1;
                    if (Name(at) != ">") return at;
                    for (int depth = 0; at > body.Start; at--)
                        if (Name(at) == ">") depth++;
                        else if (Name(at) == "<" && --depth == 0) return at - 1;
                    return open - 1;
                }
                // Where the operand ends at `last` begins: `a.b(c)[d].e`.
                int First(int last)
                {
                    int at = last;
                    while (true)
                    {
                        if (Name(at) is ")" or "]") { at = Open(at); if (Word(at - 1) && !NotCalled.Contains(Name(at - 1)) || Name(at - 1) is ")" or "]" or ">") { at = Called(at); continue; } return at; }
                        if (at > 0 && Name(at - 1) is "." or "::") { at -= 2; continue; }
                        if (at > 0 && Name(at - 1) is "new" or "spawn") return at - 1;
                        return at;
                    }
                }
                (int From, int To) Bare(int from, int to)
                {
                    while (Name(from) == "(" && Close(from) == to - 1 && Slices(tokens, from).Count == 1) (from, to) = (from + 1, to - 1);
                    return (from, to);
                }
                (int From, int To, IndexObserver.How How) Handed(int from, int to, IndexObserver.How plain)
                {
                    (from, to) = Bare(from, to);
                    var (skip, how) = Name(from) switch
                    {
                        "take!" => (1, IndexObserver.How.Move),
                        "copy!" or "copy!!" => (1, IndexObserver.How.Copy),
                        "borrow!" => (Name(from + 1) == "mut" ? 2 : 1, IndexObserver.How.Lend),
                        _ => (0, plain),
                    };
                    if (plain == IndexObserver.How.Part) how = plain;
                    (int first, int last) = Bare(from + skip, to);
                    return skip == 0 || last == first + 1 ? (first, last, how) : (from, to, plain);
                }
                string? Only(int from, int to) => to == from + 1 && body.Uses.TryGetValue(from, out var use) && use is { Read: true, Place.Field: null } ? Key(use.Place) : null;

                // The calls of the body: by the parenthesis, what each reaches.
                var calls = new List<(int At, int From, int To, int OpenAt, IndexObserver.Call Call, IndexObserver.Place? Changed)>();
                var whole = new Dictionary<(int From, int To), (IReadOnlyList<string> Targets, bool Result)>();
                for (int open = body.Start; open < body.End; open++)
                {
                    if (Name(open) != "(" || body.Fills.ContainsKey(open)) continue;
                    int name = Called(open);
                    if (!Word(name) && !body.Calls.ContainsKey(open) || NotCalled.Contains(Name(name)) && !(Name(name - 1) == ".") ||
                        body.Patterns.Any(range => Within(open, range.Key, range.Value))) continue;
                    bool dotted = Name(name - 1) is "." or "::";
                    int at = dotted ? name - 1 : Name(name - 1) is "new" or "spawn" ? name - 1 : name;
                    int from = dotted ? First(name - 2) : at, to = Close(open) + 1;
                    body.Calls.TryGetValue(open, out IndexObserver.Call? call);
                    if (call?.Kind == IndexObserver.Unresolved) { body.Gaps.Add(IndexObserver.Unresolved); continue; }
                    IndexObserver.Place? changed = null;
                    if (call is null or { Library: true })
                    {
                        string? builtin = dotted && body.Members.TryGetValue(name - 1, out string? type)
                            ? type is [>= 'A' and <= 'Z', ..] ? $"{type}.{Name(name)}" : null
                            : call is not null ? call.Target
                            : dotted ? Heads.Contains(Name(name - 2)) ? $"{Name(name - 2)}.{Name(name)}" : null
                            : Name(name - 1) == "new" ? Name(name) + ".constructor"
                            : Name(name) is "Some" or "Ok" or "Err" or "to_string" or "sleep" ? Name(name) : null;
                        if (builtin == "ActorSelf.handle_state") continue;
                        if (builtin?.StartsWith("ActorSelf.", StringComparison.Ordinal) == true) builtin = "Actor" + builtin["ActorSelf".Length..];
                        if (builtin is null) { body.Gaps.Add(IndexObserver.Unresolved); continue; }
                        if (dotted && body.Changing.Contains(name - 1))
                        {
                            if (body.Uses.TryGetValue(name - 2, out var direct) && (name - 2 == from)) changed = direct.Place;
                            else if (name - 4 == from && body.Uses.TryGetValue(name - 3, out var field)) changed = field.Place;
                            else body.Gaps.Add(IndexObserver.Writing);
                        }
                        call = new IndexObserver.Call("builtin", builtin, call?.Names ?? [], false, true);
                    }
                    calls.Add((at, from, to, open, call, changed));
                    if (call.Kind != "call") continue;
                    bool waits = call.Suspends && Name(from - 1) == "await";
                    whole[(waits ? from - 1 : from, to)] = (call.Targets, call.Suspends == waits);
                }
                List<string> Parts(int from, int to)
                {
                    List<string> found = Fields(from, to);
                    found.AddRange(whole.Where(call => from <= call.Key.From && (call.Key != (from, to) || !call.Value.Result) && Counts(from, to, call.Key.From, call.Key.To))
                        .SelectMany(call => call.Value.Targets).Select(target => target + "#return").Distinct().Order(StringComparer.Ordinal));
                    return found;
                }
                List<(string From, string Relation)> Origins(int from, int to, IndexObserver.How how)
                {
                    if (whole.TryGetValue((from, to), out var call) && call.Result) return [.. call.Targets.Select(target => (target + "#return", "RETURNED_FROM"))];
                    string relation = "DERIVED_FROM";
                    if (Only(from, to) is not null && how != IndexObserver.How.Part)
                        relation = body.Locals[body.Uses[from].Place.Local].Copies || how == IndexObserver.How.Copy ? "COPIED_FROM"
                            : how == IndexObserver.How.Lend ? "BORROWED_FROM" : "MOVED_FROM";
                    return [.. Names(from, to).Select(name => (name, relation)), .. Parts(from, to).Select(part => (part, "DERIVED_FROM"))];
                }

                // A condition is at its outermost operator, at the parenthesis around all of it, or
                // at the dot of a call, as in the coverage map and in the other compilers.
                int Condition(int from, int to)
                {
                    if (Name(from) is "unless" or "ifnot") return from;
                    if (Name(from) == "(" && Close(from) == to - 1)
                    {
                        // The condition of `for (first; condition; next)`.
                        int first = -1;
                        for (int at = from + 1, depth = 0; at < to - 1; at++)
                            if (Name(at) is "(" or "[" or "{") depth++;
                            else if (Name(at) is ")" or "]" or "}") depth--;
                            else if (depth == 0 && Name(at) == ";")
                                if (first < 0) first = at + 1; else return Condition(first, at);
                        return from;
                    }
                    int found = -1, lowest = int.MaxValue;
                    for (int at = from; at < to; at++)
                    {
                        if (Name(at) is "(" or "[" or "{") { at = Close(at); continue; }
                        if (Name(at) == "match") break;
                        if (Name(at) == "?") return at;
                        // `f<int>(x)` has no comparison.
                        if (Name(at) == "<" && at > from)
                        {
                            int end = at, open = 0;
                            do open += Name(end) == "<" ? 1 : Name(end) == ">" ? -1 : 0;
                            while (open > 0 && ++end < to && (Word(end) || Name(end) is "<" or ">" or "," or "."));
                            if (open == 0 && Name(end + 1) is "(" or "{") { at = end; continue; }
                        }
                        bool operand = at > from && (Word(at - 1) && Name(at - 1) is not ("not" or "await" or "eq" or "neq" or "is" or "ashr") || Name(at - 1) is ")" or "]" or "}" || Name(at - 1) is ['"' or '\'' or (>= '0' and <= '9'), ..]);
                        string word = Name(at);
                        if (word is "<" or ">" && Name(at + 1) == word && Name(at + 2) == word) word += word + word;
                        if (operand && OperatorPriority(word) is { } priority && priority <= lowest) (found, lowest) = (at, priority);
                        if (word.Length == 3 && word[0] is '<' or '>') at += 2;
                    }
                    if (found >= 0) return found;
                    if (Name(from) is "!" or "not" or "-" or "await") return from;
                    if (Name(to - 1) != ")") return Name(to - 2) == "." ? to - 2 : from;
                    int open2 = to - 1;
                    for (int at = from; at < to; at++) if (Name(at) is "(" && Close(at) == to - 1) { open2 = at; break; } else if (Name(at) is "(" or "[" or "{") at = Close(at);
                    return Name(open2 - 2) == "." ? open2 - 2 : from;
                }
                // A match that is returned, or the whole value of a local, is where that statement is.
                int Match(int at)
                {
                    if (Name(at - 1) is "return" or "^") return at - 1;
                    if (Name(at - 1) != "=") return at;
                    int start = at - 1;
                    while (start > body.Start && Name(start - 1) is not (";" or "{" or "}" or "do" or "then" or "done" or "fi" or "end")) start--;
                    return Name(start) is "let" or "val" or "const" ? start : at;
                }
                // `do match` is at `match`, and a call of a member at its dot.
                int Shown(IndexObserver.Site site)
                {
                    if (site.Shown != site.At) return site.Shown;
                    if (body.Given.TryGetValue(site.At, out int given)) return Name(site.At) == "stdio" ? site.At : Condition(site.At, given);
                    if (Name(site.At) == "do" && Name(site.At + 1) is "match" or "if" or "select") return site.At + 1;
                    int end = site.At;
                    while (end < body.End && Name(end) is not (";" or "}" or "")) end = Name(end) is "(" or "[" or "{" ? Close(end) + 1 : end + 1;
                    return Name(end) == ";" && Name(end - 1) == ")" && calls.Find(call => Close(call.OpenAt) == end - 1 && call.From == site.At) is { OpenAt: > 0 } member &&
                        Name(member.At) == "." && Name(site.At) != "stdio" ? member.At : site.At;
                }
                int GuardAt(IndexObserver.Guard guard) => guard.Form == "match" ? Match(guard.At)
                    : guard.From == guard.To || guard.Form == "for-in" ? guard.At : Condition(guard.From, guard.To);
                var sites = body.Sites.Values.OrderBy(site => site.Order).ThenBy(site => site.At).ToList();
                (int line, int column) = Position(tokens[body.At].Offset);
                int end = sites.Select(site => Position(tokens[site.At].Offset).Line).Append(line).Max();
                Record(new JsonObject
                {
                    ["kind"] = "function", ["id"] = id, ["qname"] = id[..id.LastIndexOf('/')], ["arity"] = int.Parse(id[(id.LastIndexOf('/') + 1)..], CultureInfo.InvariantCulture),
                    ["owner"] = owner, ["ret"] = result, ["suspends"] = suspends, ["line"] = line, ["col"] = column, ["end_line"] = end,
                    ["coverage"] = body.Gaps.Count == 0 ? "full" : "partial", ["gaps"] = List(body.Gaps), ["rejected"] = null,
                });
                void Binding(string key, string name, string type, bool mutable, string role, int? index, int token)
                {
                    var record = new JsonObject
                    {
                        ["kind"] = "binding", ["id"] = key, ["fn"] = id, ["name"] = name, ["type"] = type, ["mutable"] = mutable, ["role"] = role, ["param_index"] = index,
                    };
                    At(record, token);
                    Record(record);
                }
                if (selfBinding is not null) Binding($"{id}#self@0", "self", selfBinding, false, "self", null, body.At);
                int parameter = 0;
                foreach (var local in body.Locals.Values)
                    Binding(keys[local.Token], local.Name, local.Role == "param" && written.Parameters?.Find(one => one.Name == local.Name) is { Type.Length: > 0 } formal ? formal.Type : local.Type, local.Mutable, local.Role, local.Role is "local" or "self" ? null : parameter++, local.At);
                for (int number = 0; number < guards.Count; number++)
                {
                    var guard = guards[number];
                    var record = new JsonObject
                    {
                        ["kind"] = "guard", ["id"] = $"{id}/g{number}", ["fn"] = id,
                        ["parent"] = Innermost(guard.Body, number) is { } parent ? $"{id}/g{parent}" : null, ["form"] = guard.Form, ["arm"] = guard.Arm,
                    };
                    At(record, GuardAt(guard));
                    record["text"] = guard.From == guard.To ? "else" : source[tokens[guard.From].Offset..(tokens[guard.To - 1].Offset + tokens[guard.To - 1].Text.Length)];
                    record["reads"] = List(Names(guard.From, guard.To));
                    record["negates"] = List(guard.Negates.Select(one => $"{id}/g{numbers[one]}"));
                    Record(record);
                }
                void Used(IndexObserver.Place place, string access, int token)
                {
                    var record = new JsonObject { ["kind"] = place.Field is null ? "ref" : "field_ref", [place.Field is null ? "binding" : "field"] = Key(place), ["fn"] = id, ["access"] = access };
                    At(record, token);
                    record["guard"] = Guard(token);
                    Record(record);
                }
                foreach (var (token, use) in body.Uses) Used(use.Place, "read", token);
                foreach (var write in body.Writes.Values) Used(write.Place, "write", write.At);
                void Flows(string to, string from, string relation, int token)
                {
                    var record = new JsonObject { ["kind"] = "flow", ["fn"] = id, ["dst"] = to, ["src"] = from, ["rel"] = relation };
                    At(record, token);
                    record["guard"] = Guard(token);
                    Record(record);
                }
                foreach (var flow in body.Flows.Values)
                {
                    (int from, int to, var how) = Handed(flow.From, flow.End, flow.How);
                    foreach (var (origin, relation) in Origins(from, to, how))
                        Flows(flow.To is { } place ? Key(place) : id + "#return", origin, relation, flow.At);
                }
                foreach (var (open, fields) in body.Fills)
                {
                    int name = Called(open), at = Name(name - 1) == "new" ? name - 1 : name - 3;
                    foreach ((int from, int to, int slot) in Given(body, tokens, open, null))
                    {
                        if (slot >= fields.Length || fields[slot] is not { } field) continue;
                        Used(new IndexObserver.Place(-1, field), "write", at);
                        (int first, int last, var how) = Handed(from, to, IndexObserver.How.Move);
                        foreach (var (origin, relation) in Origins(first, last, how)) Flows(field, origin, relation, at);
                    }
                }
                foreach (var (at, _, _, open, call, changed) in calls)
                {
                    var arguments = Given(body, tokens, open, call.Names).Select(given =>
                    {
                        string? only = Only(given.From, given.To);
                        List<string> names = Names(given.From, given.To);
                        List<(string From, string How)> sources = [.. names.Select(name => (name, only is null ? "part" : "name"))];
                        if (whole.TryGetValue((given.From, given.To), out var inner) && inner.Result) sources.AddRange(inner.Targets.Select(target => (target + "#return", "result")));
                        else sources.AddRange(Parts(given.From, given.To).Select(part => (part, "part")));
                        return (given.Slot, Names: names, Direct: only is not null, Sources: sources);
                    }).ToList();
                    if (changed is { } place)
                    {
                        Used(place, "write", at);
                        foreach (string origin in arguments.SelectMany(argument => argument.Sources).Select(one => one.From).Distinct().Order(StringComparer.Ordinal))
                            Flows(Key(place), origin, "DERIVED_FROM", at);
                    }
                    foreach (string reached in call.Targets)
                    {
                        string target = call.Kind == "builtin" ? "builtin:" + reached : reached;
                        if (call.Kind != "spawn")
                            foreach (var argument in arguments)
                                foreach (var (origin, how) in argument.Sources)
                                    Flows($"{target}#param{argument.Slot}", origin, call.Kind == "send" ? "SENT_AS" : how == "result" ? "RETURNED_FROM" : how == "name" ? "PASSED_AS" : "PASSED_DERIVED", at);
                        var record = new JsonObject { ["kind"] = "call", ["fn"] = id, ["callee"] = target, ["call_kind"] = call.Kind, ["certainty"] = call.Any.Count == 0 ? "EXACT" : "MAY" };
                        At(record, at);
                        record["guard"] = Guard(at);
                        record["args"] = new JsonArray([.. arguments.Select(argument => new JsonObject { ["reads"] = List(argument.Names), ["direct"] = argument.Direct })]);
                        Record(record);
                    }
                }
                foreach (var (token, value) in body.Values)
                {
                    var record = new JsonObject
                    {
                        ["kind"] = "call", ["fn"] = id, ["callee"] = (value.Library ? "builtin:" : "") + value.Target, ["call_kind"] = "value", ["certainty"] = "MAY",
                    };
                    At(record, token);
                    (record["guard"], record["args"]) = (Guard(token), new JsonArray());
                    Record(record);
                }
                for (int number = 0; number < sites.Count; number++)
                {
                    var record = new JsonObject { ["kind"] = "site", ["id"] = $"{id}/site/{number}", ["fn"] = id };
                    At(record, Shown(sites[number]));
                    record["guard"] = Guard(sites[number].At);
                    Record(record);
                }

                // The counters. A block comes after what is in it, and a missing else after every arm.
                void Counter(char kind, int token, string key, string what, int at)
                {
                    (int shownLine, int shownColumn) = Position(tokens[at].Offset);
                    Counters.Add((Marker(kind, scope.Ordinal, token), new CoverageSiteV1(id + key, what, id, shownLine, shownColumn) { Unit = unit }));
                }
                Counter('f', body.Start, "", "function", body.At);
                int events = 1, statements = 0;
                foreach (var (_, _, count) in sites.Select(site => (site.Order, Tie: 0, Count: (Action)(() => Counter('s', site.At, $"/site/{statements++}",
                        Name(Shown(site)) is "throw" or "throw!" or "raise" or "raise!" ? "error" : "region", Shown(site)))))
                    .Concat(guards.Where(guard => guard.Form is "if" or "elif" or "else").Select(guard => (guard.End, 1,
                        (Action)(() => Counter('a', guard.Body, $"/g{numbers[guard.Body]}", "branch", GuardAt(guard))))))
                    .Concat(body.Events.Select(one => (one.Value.Order, 2, (Action)(() => Counter(one.Key.Kind, one.Key.Token, $"/coverage/{events}",
                        one.Key.Kind switch { 'e' => "branch", 'c' => "error", _ => "cleanup" }, one.Value.At)))))
                    .OrderBy(one => one.Item1).ThenBy(one => one.Item2))
                {
                    count();
                    events++;
                }
            }

            // The arguments in a pair of parentheses, and the parameter each is for.
            private static IEnumerable<(int From, int To, int Slot)> Given(IndexObserver.Body body, List<Token> tokens, int open, IReadOnlyList<string>? names)
            {
                int position = 0;
                var slices = Slices(tokens, open);
                for (int at = slices.Count - 2; at >= 0; at--)
                    if (body.Commas.Any(range => range.Key >= slices[at].From && range.Key <= slices[at].To && slices[at].To < range.Value))
                        (slices[at], slices[at + 1]) = ((slices[at].From, slices[at + 1].To), (0, 0));
                foreach ((int from, int to) in slices.Where(slice => slice.To != 0))
                {
                    bool named = to > from + 2 && tokens[from + 1].Text is ":" or "=";
                    int slot = named && names is not null ? Math.Max(0, names.ToList().IndexOf(tokens[from].Text)) : position;
                    yield return (named ? from + 2 : from, to, slot);
                    position++;
                }
            }
        }
    }
}
