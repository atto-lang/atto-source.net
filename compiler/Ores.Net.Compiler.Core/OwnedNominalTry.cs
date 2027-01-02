using System.Globalization;

namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    /// <summary>
    /// <c>try … end</c> gives a value and <c>do try … end</c> is the statement (atto-spec
    /// try-value-form-v1). <c>try { … }</c> stays a statement.
    /// </summary>
    private sealed partial class NominalSourceReader
    {
        /// <summary>A <c>try</c> value while its bodies are read.</summary>
        private sealed class TryValue(NominalType? type, string local, bool returned)
        {
            internal NominalType? Type { get; set; } = type;
            internal string Local { get; } = local;
            /// <summary>It is what the function returns, so a local that it names moves.</summary>
            internal bool Returned { get; } = returned;
            /// <summary>The number of scopes where a last expression is the value.</summary>
            internal int Depth { get; set; } = -1;
            internal bool Gave { get; set; }
            internal int Start { get; init; }
        }
        private TryValue? tryValue;

        private FormatException TryError(string message) => Error("TRY", "E_TRY_VALUE: " + message);

        private static bool ChannelWord(string word) => word is "readch" or "writech" or "select";

        /// <summary>At <c>try</c>, which before a channel word is one attempt at it.</summary>
        private bool AtTryBlock => Current.Text == "try" && !ChannelWord(tokens[index + 1].Text);

        private FormatException TwoChannelWords(string hint = "") =>
            Error("TRY", "E_CHANNEL_WORD: only one of do, nb and try can stand before a channel operation" + hint);

        /// <summary>After <c>try</c>: <c>try nb readch ch</c> is no body that starts a read.</summary>
        private void RefuseSecondChannelWord()
        {
            if (Current.Text is "nb" or "nb!" && tokens[index + 1].Text is "readch" or "writech") throw TwoChannelWords();
        }

        /// <summary>After <c>do try</c>.</summary>
        private void RequireTryBody()
        {
            RefuseSecondChannelWord();
            if (ChannelWord(Current.Text))
                throw TryError($"'try {Current.Text}' is one attempt that does not wait; begin the body with 'do {Current.Text}'");
            if (Current.Text == "{") throw TryError("'do try' takes no braces; write 'do try … end'");
        }

        /// <summary>
        /// The body of a <c>try</c>, <c>catch</c> or <c>finally</c>, in a scope that is open
        /// already. Without braces the next such word, or <c>end</c>, closes it.
        /// </summary>
        private bool TryBody(int indentation, bool braced, TryValue? value)
        {
            if (braced) Expect("{");
            else if (Current.Text == "{") throw TryError("a try that closes with 'end' has no braces");
            TryValue? outer = tryValue;
            if (value is not null) (tryValue, value.Depth) = (value, scopes.Count);
            bool leaves;
            try { leaves = braced ? Statements(indentation, "}") : Statements(indentation, "catch", "finally", "end"); }
            finally { tryValue = outer; }
            if (value is { Gave: false } && !leaves)
                throw TryError("this body ends without an expression; add one, or write 'do try … end' for the statement");
            if (value is not null) value.Gave = false;
            if (braced) Expect("}");
            return leaves;
        }

        /// <summary>After <c>try</c>, where a value is expected.</summary>
        private Value ReadTryValue(int start, bool returned)
        {
            RefuseSecondChannelWord();
            if (Current.Text == "{") throw TryError("'try { … }' is a statement and gives no value; write 'try … end'");
            if (inStateGuard) throw TryError("a try value cannot stand inside critical state code; compute it before");
            borrowObserver?.Unavailable("a try value requires its typed exception graph");
            // The bodies run before the statement that contains the value.
            if (conditionalDepth != 0 || evaluatedEffects != hoistedEffects || ReadsBefore(start))
                throw TryError("bind the value of this try to a local first");
            TryValue? outer = tryValue;
            var value = new TryValue(expectedExpression, "__try_" + nextBinding++, returned) { Start = start };
            var statement = (conditionalDepth, statementIndentation, statementStart);
            int floor = loopBreakFloor, at = output.Length, indentation = statementIndentation;
            loopBreakFloor = loops.Count;
            bool never;
            try { never = TryStatementAsPart(indentation, value); }
            finally
            {
                (conditionalDepth, statementIndentation, statementStart) = statement;
                (tryValue, loopBreakFloor) = (outer, floor);
            }
            hoistedEffects = evaluatedEffects;
            if (never || value.Type is not { } type) throw TryError("no body of this try gives a value");
            output.Insert(at, new string(' ', indentation * 4) + $"{TypeCode(type)} {value.Local} = default!;\n");
            finishedTries[start] = index;
            return new Value(type, type.Owned ? Access.Owned : Access.Value, value.Local, Writable: type.Owned && !type.Shared);
        }

        /// <summary>The last expression of a body, or <c>return</c> with it, is the value.</summary>
        private void GiveTryValue(TryValue given, int indentation)
        {
            // `return p` gives up what the local owns, wherever the value goes.
            int start = index;
            if (Take("return") || given.Returned) returnedAt = index;
            Value value = Expression(expected: given.Type);
            if (tokens[start].Text is not ("return" or "match" or "if" or "ifnot" or "unless" or "try")) indexObserver?.Given(start, index);
            Take(";");
            RequireRetainableValue(value);
            if (value.Type.Void) throw Error("TYPE", "a body of a try value gives void; write 'do try … end' for the statement");
            NominalType type = given.Type ?? value.Type;
            RequireType(value, type);
            if (type.Owned && value.Mode != Access.Owned) throw Error("OWNERSHIP", "a body of a try value must give a copy or a new value");
            (given.Type, given.Gave) = (type, true);
            Line(indentation, $"{given.Local} = {value.Code};");
        }

        /// <summary>
        /// Where the <c>try</c> values that are read already end, by their first token.
        /// Their bodies have run, and only their own results are left of them.
        /// </summary>
        private readonly Dictionary<int, int> finishedTries = [];

        /// <summary>
        /// Whether the statement so far names anything that the <c>try</c> could change before
        /// it is read. What cannot change is a local that nothing can set, and its methods. A
        /// number, bool or text in a local changes only where its name is assigned: a lambda
        /// that changes it takes it over. The same holds for which object a local names, and
        /// the loan of the earlier argument keeps the <c>try</c> from changing that object.
        /// </summary>
        private bool ReadsBefore(int start)
        {
            HashSet<string>? changed = null;
            for (int at = AfterTarget(statementStart, start); at < start; at++)
            {
                if (keptReads.TryGetValue(at, out var kept)) { at = kept.End - 1; continue; }
                if (finishedTries.TryGetValue(at, out int past)) { at = past - 1; continue; }
                string word = tokens[at].Text;
                if (word == "[" || word.StartsWith('"') && word.Contains("${", StringComparison.Ordinal)) return true;
                if (tokens[at - 1].Text == ".") continue;
                bool self = word == "self";
                Binding? binding = null;
                for (int scope = scopes.Count - 1; scope >= 0 && binding is null; scope--) scopes[scope].TryGetValue(word, out binding);
                if (!self && binding is null) continue;
                bool method = tokens[at + 1].Text == "." && tokens[at + 3].Text == "(";
                if (tokens[at + 1].Text == "." && !method) return true;
                if (binding is { Mutable: true } && !((binding.Type.Scalar || binding.Type.Owned) && !(changed ??= ChangedInTry()).Contains(word)))
                    return !binding.Type.Owned ? true : throw Error("BORROW", word +
                        " cannot be set here, because the expression around this try still uses it; bind the value of the try to a local first");
            }
            return false;
        }

        /// <summary>
        /// The numbers, bools and texts that the statement reads before its first
        /// <c>try</c> value, by the first token of the read. They keep what they were then.
        /// </summary>
        private readonly Dictionary<int, (int End, NominalType Type, string Local)> keptReads = [];

        /// <summary>
        /// In <c>set k &lt;- k + f(try set k &lt;- 5; k end)</c> the bodies run before the
        /// statement, so what it reads first goes into a local. Only plain names and fields.
        /// </summary>
        private void KeepEarlierReads(int indentation)
        {
            int start = index, first = start;
            // The head of an `if` runs once. A loop reads its head again each time.
            if (Current.Text is "if" or "ifnot" or "unless") first++;
            for (; !(tokens[first].Text == "try" && !ChannelWord(tokens[first + 1].Text)); first++)
                if (tokens[first].Text is "" or ";" or "{" or "}" or "=>" or "->" or "fnc" or "do" or "then" or "over" or "if" or "match" or
                    "while" or "for" or "loop" or "end" or "catch" or "finally") return;
                        HashSet<string>? changed = null;
            for (int at = AfterTarget(start, first); at < first; at++)
            {
                string word = tokens[at].Text;
                if (tokens[at - 1].Text is "." or "mut" or "++" or "--") continue;
                bool field = tokens[at + 1].Text == ".";
                string next = tokens[at + (field ? 3 : 1)].Text;
                // A call, a longer path, or a change such as `n += 1`.
                if (next is "." or "(" or "[" or "<" or "++" or "--" or "=" or "<-" || tokens[at + (field ? 4 : 2)].Text == "=" ) continue;
                Binding? binding = null;
                for (int scope = scopes.Count - 1; scope >= 0 && binding is null; scope--) scopes[scope].TryGetValue(word, out binding);
                if (field ? word != "self" && binding is null
                    : binding is not { Mutable: true, Type.Scalar: true } || !(changed ??= ChangedInTry(first, EndOfCode(start, statement: true))).Contains(word)) continue;
                index = at;
                Value read = Prefix();
                (int end, index) = (index, start);
                if (!read.Type.Scalar || end != at + (field ? 3 : 1)) continue;
                string local = "__before_" + nextBinding++;
                Line(indentation, $"{TypeCode(read.Type)} {local} = {read.Code};");
                keptReads[at] = (end, read.Type, local);
                at = end - 1;
            }
        }

        /// <summary>Where the value starts in <c>set a &lt;-</c>, <c>set a.b &lt;-</c> or a declaration.</summary>
        private int AfterTarget(int from, int start)
        {
            if (tokens[from].Text == "set" && tokens[from + 2].Text == "<-") return from + 3;
            if (tokens[from].Text == "set" && tokens[from + 2].Text == "." && tokens[from + 4].Text == "<-")
            {
                // The try may change what is in the object, but not which object it is.
                string owner = tokens[from + 1].Text;
                for (int at = start, end = EndOfCode(from, statement: true); at < end; at++)
                    if (tokens[at].Text == owner && tokens[at - 1].Text is not "." && (tokens[at - 1].Text == "take!" || tokens[at + 1].Text is "<-" or "=")) return from;
                return from + 5;
            }
            if (tokens[from].Text is "let" or "val" or "const")
                while (from < start && tokens[from].Text is not ("=" or "<-")) from++;
            return from;
        }

        /// <summary>The names that the <c>try</c> whose first body starts here may change.</summary>
        private HashSet<string> ChangedInTry()
        {
            int end = EndOfCode(index, statement: false);
            while (tokens[end].Text is "catch" or "finally") end = EndOfCode(end + 1, statement: false);
            return ChangedInTry(index, end);
        }

        private HashSet<string> ChangedInTry(int start, int end)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int at = start; at < end; at++)
                // `n += 1` is `n`, `+` and `=`.
                if (tokens[at - 1].Text is "set" or "mut" or "++" or "--" || tokens[at + 1].Text is "<-" or "=" or "++" or "--" ||
                    tokens[at + 2].Text == "=") names.Add(tokens[at].Text);
            return names;
        }

        /// <summary>Whether the statement here is the last of a body that gives a value, and an expression.</summary>
        private bool AtTryResult(string[] terminators)
        {
            int at = index + (Current.Text == "return" ? 1 : 0);
            string word = tokens[at].Text;
            if (word is "val" or "let" or "const" or "set" or "do" or "while" or "for" or "loop" or "writech" or "return" or
                    "throw!" or "raise!" or "throw" or "raise" or "panic" or "panic!" or "drop" or "drop!" or "stop!" or "break" or "continue" or "defer" ||
                word is "ifnot" or "unless" or "if" && OpensBlock(at) is not "then" ||
                word == "try" && tokens[at + 1].Text == "{" || word == "task" && tokens[at + 1].Text == "scope" ||
                SuspendWord(word) && tokens[at + 1].Text == "defer" || at == index && (AtMatchStatement() || AtPlainAssignment())) return false;
            at = EndOfCode(at, statement: true);
            if (tokens[at].Text == ";") at++;
            return terminators.Contains(tokens[at].Text, StringComparer.Ordinal);
        }

        /// <summary>The word that ends the head of the <c>if</c> or <c>select</c> at <paramref name="at"/>.</summary>
        private string OpensBlock(int at)
        {
            for (int nested = 0; tokens[++at].Text.Length != 0;)
            {
                string word = tokens[at].Text;
                if (nested == 0 && word is "then" or "do" or "over" or "{") return word;
                nested += word switch { "(" or "[" => 1, ")" or "]" => -1, _ => 0 };
            }
            return "";
        }

        /// <summary>
        /// The first <c>catch</c>, <c>finally</c>, closing word or bracket that belongs to what
        /// is around the code at <paramref name="at"/>; for one statement, also its <c>;</c>.
        /// </summary>
        private int EndOfCode(int at, bool statement)
        {
            int brackets = 0, words = 0;
            for (; tokens[at].Text.Length != 0; at++)
            {
                string word = tokens[at].Text;
                if (word is "(" or "[" or "{") brackets++;
                else if (word is ")" or "]" or "}") { if (brackets-- == 0) return at; }
                else if (brackets != 0 || tokens[at - 1].Text == ".") continue;
                else if (word is "end" or "fi") { if (words-- == 0) return at; }
                else if (word == "match" || word == "try" && !ChannelWord(tokens[at + 1].Text) && tokens[at + 1].Text != "{" ||
                    word is "if" or "ifnot" or "unless" && OpensBlock(at) != "{" ||
                    word == "select" && OpensBlock(at) != "{") words++;
                // `catch` and `finally` with braces follow a `try { … }` inside the code.
                else if (words == 0 && word is "catch" or "finally" && !AtBracedHandler(at)) return at;
                else if (words == 0 && statement && word == ";") return at;
            }
            return at;
        }

        /// <summary>At <c>catch</c> or <c>finally</c>: whether its body has braces.</summary>
        private bool AtBracedHandler(int at)
        {
            if (tokens[++at].Text == "(")
                while (tokens[at - 1].Text is not (")" or "")) at++;
            return tokens[at].Text == "{";
        }
    }
}
