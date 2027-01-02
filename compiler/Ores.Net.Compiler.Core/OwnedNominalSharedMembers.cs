using System.Text;

namespace Ores.Net.Compiler;

// `option.map(f)`, `array.filter(f)` and the other members of Option, Result and Array whose
// bodies are shared Atto functions: `value.member(args)` is `member(value, args)` of
// alloc/option_with, alloc/result_with or alloc/array_with. `f::compose g` and `f::and_then g`
// are functions of alloc/callable in the same way. contracts/virtual-members-v1 in
// atto-common-source lists them.
public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        private const string SharedPrefix = "@atto.alloc/";

        private static readonly HashSet<string> SharedMembers = new(StringComparer.Ordinal)
        {
            "map", "map_err", "and_then", "or_else", "unwrap_or", "unwrap_or_else", "ok", "ok_or", "ok_or_else", "flatten", "transpose",
            "filter", "reduce",
        };

        // They are compiled only into a program that uses a member, as units of their own.
        private static readonly ResolvedSourceUnit[] SharedMemberUnits =
            [SharedMemberUnit("option_with"), SharedMemberUnit("result_with"), SharedMemberUnit("array_with"), SharedMemberUnit("callable")];

        private static ResolvedSourceUnit SharedMemberUnit(string name) =>
            new(SharedPrefix + name, Encoding.UTF8.GetString(SharedLibraryUnits.Read("alloc/" + name)), false, null, []);

        private static bool NeedsSharedMembers(IReadOnlyList<ResolvedSourceUnit> units, SourceScope[] scopes) =>
            !units.Any(unit => SharedMemberUnits.Any(known => known.Identity == unit.Identity)) &&
            scopes.Any(scope => Enumerable.Range(0, Math.Max(0, scope.Tokens.Count - 2)).Any(at => AtFunctionMethod(scope.Tokens, at) || scope.Tokens[at].Text == "." &&
                scope.Tokens[at + 2].Text == "(" && SharedMembers.Contains(scope.Tokens[at + 1].Text)));

        private static bool AtFunctionMethod(List<Token> tokens, int at) =>
            tokens[at].Text == "::" && tokens[at + 1].Text is "compose" or "and_then";

        // `f::compose g`, `f::compose::call g` and `f::compose::do g` become `f::compose(g)`
        // (atto-spec explicit-invocation-v1). Nothing can name the method without calling it.
        private static void GroupFunctionMethods(List<Token> tokens)
        {
            for (int at = 0; at < tokens.Count - 2; at++)
            {
                if (!AtFunctionMethod(tokens, at)) continue;
                string method = tokens[at + 1].Text;
                FormatException Refused(int place, string why) =>
                    new($"NET_NOMINAL_INTRINSIC: E_INTRINSIC: {why} at offset {tokens[place].Offset}");
                int from = at + 2;
                if (tokens[from].Text == "::")
                {
                    if (tokens[from + 1].Text is not ("call" or "do")) throw Refused(from, $"::{method} can only be called, as in `f::{method} g`");
                    tokens.RemoveRange(from, 2);
                }
                if (tokens[from].Text == "(")
                {
                    int functions = 1, inside = 0;
                    bool parameters = false; // the ones of a lambda have commas of their own
                    for (int place = from; tokens[place].Text.Length != 0; place++)
                    {
                        string text = tokens[place].Text;
                        inside += text is "(" or "[" or "{" ? 1 : text is ")" or "]" or "}" ? -1 : 0;
                        if (inside == 0) break;
                        if (inside == 1 && text == "|") parameters = !parameters;
                        if (inside == 1 && text == "," && !parameters) functions++;
                    }
                    if (functions != 1)
                        throw new FormatException($"NET_NOMINAL_ARITY: E_ARITY: ::{method} takes one function, found {functions} at offset {tokens[at].Offset}");
                    continue;
                }
                int end = from;
                // The parameters of a lambda may have commas.
                if (tokens[end].Text == "|") end = tokens.FindIndex(end + 1, token => token.Text is "|" or "") + 1;
                for (int depth = 0; tokens[end].Text.Length != 0; end++)
                {
                    string text = tokens[end].Text;
                    if (depth == 0 && text is ")" or "]" or "}" or "," or ";" or "|>") break;
                    if (depth == 0 && AtFunctionMethod(tokens, end)) throw Refused(end, $"put parentheses around one of the calls of ::{method}");
                    depth += text is "(" or "[" or "{" ? 1 : text is ")" or "]" or "}" ? -1 : 0;
                }
                if (end == from) throw Refused(from, $"::{method} needs a function");
                tokens.Insert(end, new Token(")", tokens[end].Offset));
                tokens.Insert(from, new Token("(", tokens[from].Offset));
            }
        }

        private Value SharedMember(Value receiver, string member)
        {
            bool lent = receiver.Type.Name == "Array";
            SourceScope unit = sourceByIdentity[SharedPrefix + (lent ? "array_with" : receiver.Type.Callable ? "callable" : receiver.Type.Option ? "option_with" : "result_with")];
            string name = unit.Canonical(member);
            if (!templates.TryGetValue(name, out Template? template))
                throw Error("TAGGED", $"{DescribeType(receiver.Type)} has no member {member}");
            borrowObserver?.Unavailable("shared member requires its call graph");
            // An array is only lent. An option or a result that holds only copyable values stays
            // where it is, as in a match.
            receiver = lent ? CheckArgument(receiver, receiver.Type, ParameterMode.Borrow)
                : CopyableSum(receiver.Type) && receiver.Mode != Access.Owned ? CheckArgument(receiver, receiver.Type, ParameterMode.Take)
                : ConsumeIntrinsicReceiver(receiver);
            Method body = InstantiateFunction(name, template, receiver.Type);
            string arguments = Arguments([.. body.Parameters.Skip(1)], lent ? receiver : null);
            return new Value(body.Result, body.Result.Owned ? Access.Owned : Access.Value,
                $"NominalProgram.{CallableCode(body)}({receiver.Code}{(arguments.Length == 0 ? "" : ", " + arguments)})",
                Writable: body.Result.Owned && !body.Result.Shared);
        }
    }
}
