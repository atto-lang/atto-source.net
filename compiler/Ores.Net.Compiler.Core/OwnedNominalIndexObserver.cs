namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        /// <summary>Notes for <c>--index</c> what the checker resolves. Null for every other command.</summary>
        internal IndexObserver? indexObserver;

        /// <summary>
        /// What the checker resolved, by the token it is written at. Some bodies are read more
        /// than once; the last reading of a token counts, so nothing is listed twice.
        /// </summary>
        internal sealed class IndexObserver
        {
            internal enum How { Move, Lend, Copy, Part }

            /// <summary>A local, by the token that declares it, or a field.</summary>
            internal readonly record struct Place(int Local, string? Field = null, bool Own = false);
            internal sealed record Local(string Name, string Type, bool Mutable, string Role, int At, int Token, bool Copies, int Order);
            internal sealed record Use(Place Place, bool Read);
            internal sealed record Write(Place Place, int At);
            internal sealed record Flow(Place? To, int At, int From, int End, How How);
            internal sealed record Call(string Kind, string Target, IReadOnlyList<string> Names, bool Suspends, bool Library)
            {
                /// <summary>The methods a call through an interface can reach, if there are several.</summary>
                internal IReadOnlyList<string> Any { get; init; } = [];
                internal IReadOnlyList<string> Targets => Any.Count == 0 ? [Target] : Any;
            }
            internal sealed record Guard(string Form, int Arm, int At, int From, int To, int Body, int End, IReadOnlyList<int> Negates);
            internal sealed record Site(int At, int Order, int Shown);
            /// <summary>What counts besides entries, statements and arms: a missing else, a catch or a cleanup.</summary>
            internal sealed record Event(char Kind, int At, int Order);

            internal sealed class Body(object method, string key, int at, int start)
            {
                internal object Method { get; } = method;
                internal string Key { get; } = key;
                internal int At { get; } = at;
                internal int Start { get; } = start;
                internal int End { get; set; }
                internal Dictionary<Binding, int> Bindings { get; } = new(ReferenceEqualityComparer.Instance);
                internal SortedDictionary<int, Local> Locals { get; } = [];
                internal HashSet<Binding> Hidden { get; } = new(ReferenceEqualityComparer.Instance);
                internal SortedDictionary<int, Use> Uses { get; } = [];
                internal SortedDictionary<(int At, int Local), Write> Writes { get; } = [];
                internal SortedDictionary<(int At, int Local), Flow> Flows { get; } = [];
                /// <summary>By the token of the opening parenthesis.</summary>
                internal SortedDictionary<int, Call> Calls { get; } = [];
                /// <summary>What a member is called on, by the token of the dot.</summary>
                internal Dictionary<int, string> Members { get; } = [];
                internal HashSet<int> Changing { get; } = [];
                /// <summary>`new` of a class without a constructor: the fields it fills, by the parenthesis.</summary>
                internal SortedDictionary<int, string?[]> Fills { get; } = [];
                internal SortedDictionary<int, (string Target, bool Library)> Values { get; } = [];
                internal SortedDictionary<int, Guard> Guards { get; } = [];
                internal SortedDictionary<int, Site> Sites { get; } = [];
                internal Dictionary<int, int> Given { get; } = [];
                /// <summary>By the token of the counter, which is in front of the block.</summary>
                internal SortedDictionary<(int Token, char Kind), Event> Events { get; } = [];
                /// <summary>Parts of a value that do not take part in it.</summary>
                internal SortedDictionary<int, int> Inside { get; } = [];
                /// <summary>The values that the arms of `return match` give, by the token of `match`.</summary>
                internal Dictionary<int, List<(int From, int To)>> Answers { get; } = [];
                /// <summary>Where a comma does not end an argument: in a match and in a select.</summary>
                internal SortedDictionary<int, int> Commas { get; } = [];
                internal SortedDictionary<int, int> Lambdas { get; } = [];
                internal SortedDictionary<int, int> Patterns { get; } = [];
                internal SortedSet<string> Gaps { get; } = new(StringComparer.Ordinal);
            }

            private sealed class Answers(int start) { internal int Start { get; } = start; internal List<(int From, int To)> Found { get; } = []; }
            private readonly List<Answers?> answers = [];
            private readonly Dictionary<(string Unit, int Start), Body> bodies = [];
            private readonly List<(int At, int From, int To)> matches = [];
            private int statement, arm = -1;

            internal IEnumerable<Body> Bodies => bodies.Values;
            internal Body? Now { get; private set; }

            internal const string Choices = "ternary arms are not guard-indexed", Arms = "match arms are guarded by the subject only",
                Caught = "sources-of-caught-errors-not-exported", LambdaValues = "parameters-and-results-of-lambdas-not-exported",
                Writing = "writes-into-objects-not-exported", OtherFields = "fields-of-other-objects-not-exported",
                Unresolved = "unresolved-calls-not-exported", Unnamed = "references-without-a-record-not-exported",
                Instances = "only-one-instance-of-a-generic-exported", Selected = "select arms are not guard-indexed",
                Unused = "body-of-a-generic-without-a-use-not-exported";

            internal void Begin(object method, string unit, string key, int at, int start)
            {
                answers.Clear(); matches.Clear(); arm = -1; statement = start;
                (Declares, Matched) = (-1, -1);
                // Another instance of the same generic declaration says the same about other types.
                if (bodies.TryGetValue((unit, start), out Body? known) && !ReferenceEquals(known.Method, method))
                {
                    known.Gaps.Add(Instances);
                    Now = null;
                    return;
                }
                bodies[(unit, start)] = Now = new Body(method, key, at, start);
            }
            internal void End(int end) { if (Now is { } body) body.End = end; Now = null; }

            internal void Gap(string what) => Now?.Gaps.Add(what);

            /// <summary>A statement starts. <paramref name="order"/> is where it runs, if that is later, and <paramref name="shown"/> where it is listed.</summary>
            internal void Statement(int at, int order = -1, int shown = -1)
            {
                arm = -1;
                statement = at;
                if (Now is { } body) body.Sites[at] = new Site(at, order < 0 ? at : order, shown < 0 ? at : shown);
            }
            internal int StatementAt => statement;
            /// <summary>The statement is an expression that gives the value of a `try`.</summary>
            internal void Given(int at, int end) { if (Now is { } body) body.Given[at] = end; }
            /// <summary>A block that may run has been read up to <paramref name="end"/>. It is listed at <paramref name="at"/>.</summary>
            internal void Block(char kind, int token, int at, int end) { if (Now is { } body) body.Events[(token, kind)] = new Event(kind, at, end); }

            /// <summary>The declaration whose value may be a match, and where that match ended.</summary>
            internal int Declares { get; set; } = -1;
            internal int Matched { get; set; } = -1;
            /// <summary>
            /// The match at <paramref name="at"/> is the whole value of a local. It is a statement after
            /// the declaration, and giving its value to the local is another one, as in the other compilers.
            /// </summary>
            internal bool Binds(int at, string before)
            {
                if (before is "return" or "^") return false;
                (int declares, Declares) = (Declares, -1);
                if (declares < 0 || before != "=") return false;
                if (Now is { } body) body.Sites[at] = new Site(at, at, declares);
                return true;
            }
            internal void Bound(int end, int declares)
            {
                Matched = end;
                if (Now is { } body) body.Sites[end] = new Site(end, end, declares);
            }

            /// <summary>An arm of a match starts at this token, so what it binds is a part of the subject.</summary>
            internal void Arm(int at) => arm = at;
            internal void ArmBody(int at) { if (arm >= 0 && Now is { } body) body.Patterns[arm] = at; }

            internal void Hide(Binding binding) => Now?.Hidden.Add(binding);

            /// <summary>A name is declared. <paramref name="token"/> is the name and <paramref name="at"/> its declaration.</summary>
            internal void Declare(Binding binding, string type, string role, int token, int at, bool mutable, int order)
            {
                bool copies = binding.Type.Copy || PlainSum(binding.Type);
                if (Now is not { } body) return;
                if (arm >= 0) at = arm;
                body.Bindings[binding] = token;
                body.Locals[token] = new Local(binding.Name, type, mutable, role, at, token, copies, order);
                if (arm >= 0 && matches.Count != 0 && matches[^1] is { To: >= 0 } subject)
                    body.Flows[(at, token)] = new Flow(new Place(token), at, subject.From, subject.To, How.Part);
            }
            internal Place? PlaceOf(Binding? binding) => binding is not null && Now is { } body && body.Bindings.TryGetValue(binding, out int at)
                ? new Place(at) : null;
            /// <summary>A binding that stands for another one inside a task or a lambda.</summary>
            internal void Same(Binding copy, Binding original)
            {
                if (Now is not { } body || ReferenceEquals(copy, original)) return;
                if (body.Bindings.TryGetValue(original, out int at)) body.Bindings[copy] = at;
                else if (body.Hidden.Contains(original)) body.Hidden.Add(copy);
            }

            internal void Read(Binding binding, int token)
            {
                if (Now is not { } body) return;
                if (PlaceOf(binding) is { } place) body.Uses[token] = new Use(place, true);
                else if (!body.Hidden.Contains(binding)) body.Gaps.Add(Unnamed);
            }
            internal void Field(int dot, string? field, bool own)
            {
                if (Now is not { } body) return;
                if (field is null) body.Gaps.Add(OtherFields);
                else body.Uses[dot] = new Use(new Place(-1, field, own), true);
            }

            /// <summary>The value in these tokens goes to a name that was just declared.</summary>
            internal void Initialize(Binding binding, int head, int from, int end, bool lends, bool part, bool written = true)
            {
                if (Now is not { } body || PlaceOf(binding) is not { } place) return;
                if (written) body.Writes[(head, place.Local)] = new Write(place, head);
                body.Flows[(head, place.Local)] = new Flow(place, head, from, end, part ? How.Part : lends ? How.Lend : How.Move);
            }

            /// <summary>`set target &lt;- value`, `target++` or `target += value`.</summary>
            internal void Assign(int head, int target, int targetEnd, int value, int end, bool keeps, bool moves)
            {
                if (Now is not { } body) return;
                int token = targetEnd == target + 1 ? target : targetEnd - 2;
                if (!body.Uses.TryGetValue(token, out Use? use) || token != target && use.Place.Field is null)
                {
                    body.Gaps.Add(Writing);
                    return;
                }
                if (!keeps) body.Uses.Remove(token);
                body.Writes[(head, use.Place.Local)] = new Write(use.Place, head);
                body.Flows[(head, use.Place.Local)] = new Flow(use.Place, head, keeps ? target : value, end,
                    keeps ? How.Part : moves ? How.Move : How.Lend);
            }

            /// <summary>A value is written to the channel in the tokens from <paramref name="target"/> to <paramref name="targetEnd"/>.</summary>
            internal void Give(int target, int targetEnd, int end)
            {
                if (Now is not { } body) return;
                int token = targetEnd == target + 1 ? target : targetEnd - 2;
                if (!body.Uses.TryGetValue(token, out Use? use) || token != target && use.Place.Field is null)
                {
                    body.Gaps.Add(Writing);
                    return;
                }
                body.Writes[(target, use.Place.Local)] = new Write(use.Place, target);
                body.Flows[(target, use.Place.Local)] = new Flow(use.Place, target, targetEnd + 1, end, How.Part);
            }

            internal void Return(int head, int from, int end)
            {
                if (Now is not { } body || from == end) return;
                if (answers.Count == 0 && body.Answers.TryGetValue(from, out var arms) && body.Commas.GetValueOrDefault(from) >= end - 1)
                    foreach ((int first, int last) in arms) body.Flows[(first, -2)] = new Flow(null, first, first, last, How.Move);
                else if (answers.Count == 0) body.Flows[(head, -2)] = new Flow(null, head, from, end, How.Move);
                else answers[^1]?.Found.Add((from, end));
            }

            /// <summary>
            /// A state block or a task: only what it returns takes part in the value around it.
            /// </summary>
            internal void EnterBlock(int start) => answers.Add(new Answers(start));
            internal void EnterAnswer() => answers.Add(null);
            internal void LeaveBlock(int end)
            {
                Answers? block = answers[^1];
                answers.RemoveAt(answers.Count - 1);
                if (Now is not { } body || block is null) return;
                int start = block.Start;
                foreach ((int from, int to) in block.Found)
                {
                    if (start < from) body.Inside[start] = from;
                    start = to;
                }
                body.Inside[start] = end;
            }
            internal void LeaveLambda(int start, int end)
            {
                answers.RemoveAt(answers.Count - 1);
                if (Now is not { } body) return;
                body.Lambdas[start] = end;
                body.Gaps.Add(LambdaValues);
            }

            internal void Target(int open, Call call) { if (Now is { } body) body.Calls[open] = call; }
            internal void Value(int token, string target, bool library) { if (Now is { } body) body.Values[token] = (target, library); }
            internal void Fill(int open, string?[] fields) { if (Now is { } body) body.Fills[open] = fields; }
            internal void Member(int dot, string type) { if (Now is { } body) body.Members[dot] = type; }
            internal void Changes(int dot) => Now?.Changing.Add(dot);

            /// <summary>A body that runs under a condition. The key is where the body starts.</summary>
            internal void Branch(string form, int arm, int at, int from, int to, int body, int end, IReadOnlyList<int> negates)
            {
                if (Now is { } now) now.Guards[body] = new Guard(form, arm, at, from, to, body, end, negates);
            }

            internal void MatchStart(int at, int from) => matches.Add((at, from, -1));
            internal void MatchSubject(int to) => matches[^1] = matches[^1] with { To = to };
            internal void Answer(int from, int to)
            {
                if (Now is not { } body) return;
                int at = matches[^1].At;
                if (!body.Answers.TryGetValue(at, out var values)) body.Answers[at] = values = [];
                values.RemoveAll(value => value.From == from);
                values.Add((from, to));
            }
            internal void Commas(int from, int to) { if (Now is { } body) body.Commas[from] = to; }
            internal void MatchEnd(int end)
            {
                (int at, int from, int to) = matches[^1];
                matches.RemoveAt(matches.Count - 1);
                arm = -1;
                if (to < 0) return;
                Gap(Arms);
                Commas(at, end);
                Branch("match", 0, at, from, to, to + 1, end, []);
            }
        }
    }
}
