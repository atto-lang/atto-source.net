using System.Globalization;

namespace Ores.Net.Compiler;

[Flags]
internal enum MatchTags { Negative = 1, Positive = 2, Any = Negative | Positive }

internal sealed record StructuredMatchArm(MatchTags Tags, long? Literal, string? Binding, IrValueType? BindingType,
    StructuredExpr? Guard, IReadOnlyList<StructuredStmt>? Body, StructuredExpr? Value, bool WholeAlias = false, IReadOnlyList<long>? LiteralGroup = null);
internal sealed record StructuredMatch(StructuredExpr Subject, IReadOnlyList<StructuredMatchArm> Arms,
    IrValueType Type, bool Completes, bool IsSwitch = false);
internal sealed record StructuredDoMatch(int At, StructuredMatch Match) : StructuredStmt(At);
internal sealed record StructuredMatchValue(int At, StructuredMatch Match) : StructuredExpr(At, Match.Type);

public static partial class OresStructuredParser
{
    private sealed partial class Reader
    {
        private StructuredExpr ReadMatchValue(int offset, int depth, StructuredExpr? receiver = null)
        {
            var match = ReadMatch(depth + 1, imperative: false,
                writebackRoot: receiver is null && matchWritebackRoot == offset, receiver: receiver);
            var children = new List<StructuredExpr> { match.Subject };
            foreach (var arm in match.Arms)
            {
                if (arm.Guard is { } guard) children.Add(guard);
                children.Add(arm.Value!);
            }
            return TaggedPostfix(TypedNode(new StructuredMatchValue(offset, match), children.ToArray()), depth);
        }

        private StructuredMatch ReadMatch(int depth, bool imperative, bool writebackRoot = false,
            StructuredExpr? receiver = null)
        {
            Budget(depth);
            IrValueType? result = imperative ? IrValueType.Void : null;
            if (!imperative && Take("<"))
            {
                if (Take("ret")) Expect("=");
                result = Type();
                Expect(">");
            }

            // The result annotation describes the arms, never the scrutinee.
            var context = expectedExpressionType;
            expectedExpressionType = null;
            try
            {
                var subject = receiver ?? Expr(depth + 1);
                if (subject.Type is not (IrValueType.I64 or IrValueType.Bool or IrValueType.OptionI64) && !subject.Type.IsResult())
                    throw Error("MATCH_TYPE_UNSUPPORTED: match requires int, bool, Option<int> or a closed Result");
                Expect("over");
                string end = Take("{") ? "}" : "end";
                var arms = new List<StructuredMatchArm>();
                MatchTags uncovered = MatchTags.Any;
                var coveredLiterals = new HashSet<long>();
                bool completes = !imperative;
                while (Current.Text is "on" or "is")
                {
                    Take("on"); // optional only when the next token is the type-test introducer
                    if (++statements > MaxStatements) throw Error("Structured match statement budget exceeded");
                    var literal = subject.Type == IrValueType.I64 && Current.Text != "is" ? ReadMatchLiteral() : null;
                    var (tags, binding, bindingType) = literal is null
                        ? ReadMatchPattern(subject.Type) : ((MatchTags)0, null, null);
                    if (literal is long n ? uncovered == 0 || coveredLiterals.Contains(n) : (tags & uncovered) == 0)
                        throw Error("MATCH_UNREACHABLE_ARM: prior unguarded arms already cover this pattern");

                    // Only copied scalar subjects have this first whole-alias lowering.
                    bool wholeAlias = Take("as");
                    bool rebind = false;
                    if (wholeAlias)
                    {
                        if (binding is not null || subject.Type is not (IrValueType.I64 or IrValueType.Bool))
                            throw Error("MATCH_ALIAS_UNSUPPORTED: whole aliases require an unbound scalar pattern");
                        rebind = Current.Text == "rebind" && index + 1 < tokens.Count &&
                            tokens[index + 1].Text is not ("when" or "->" or ":" or "{");
                        if (rebind) index++;
                        if (Current.Text == "mut")
                            throw Error("MATCH_ALIAS_MUT_UNSUPPORTED: scalar aliases have no writable referent");
                        if (rebind && Current.Text is "const" or "val" or "let")
                            throw Error("MATCH_ALIAS_MODIFIER: conflicting alias modifiers");
                        if (Take("const") || Take("val")) { }
                        else if (Take("let")) rebind = true;
                        if (Current.Text == "rebind" && index + 1 < tokens.Count &&
                            tokens[index + 1].Text is not ("when" or "->" or ":" or "{"))
                            throw Error("MATCH_ALIAS_MODIFIER: duplicate alias modifier");
                        if (Current.Text == "mut")
                            throw Error("MATCH_ALIAS_MUT_UNSUPPORTED: scalar aliases have no writable referent");
                        if (Current.Text is "int" or "bool" or "boolean" or "Option" or "Array" or "Result")
                        {
                            if (Type() != subject.Type)
                                throw Error("MATCH_ALIAS_TYPE: annotation must equal the subject type");
                        }
                        binding = Name();
                        if (binding == "_") throw Error("MATCH_ALIAS_UNSUPPORTED: discard is not a named alias");
                        bindingType = subject.Type;
                    }

                    var scope = new Dictionary<string, LocalBinding>(StringComparer.Ordinal);
                    if (binding is not null)
                    {
                        if (scopes.Any(outer => outer.ContainsKey(binding)) || FindAggregate(binding) is not null)
                            throw Error("Match binder shadows a visible local");
                        scope.Add(binding, new LocalBinding(bindingType!.Value, StructuredBindingKind.Val, null));
                    }
                    scopes.Add(scope);
                    try
                    {
                        if (!imperative && Take(":"))
                        {
                            var armType = Type();
                            if (armType == IrValueType.Void || result is { } known && known != armType)
                                throw Error("MATCH_ARM_TYPE: arm annotation must agree with the match value type");
                            result ??= armType;
                        }
                        var guard = Take("when") ? Expr(depth + 1) : null;
                        if (guard is not null) Require(guard, IrValueType.Bool, "Match guard must be bool");
                        else if (literal is long covered) coveredLiterals.Add(covered);
                        else uncovered &= ~tags;
                        // Guard checking sees a fixed slot; only the selected arm may rebind.
                        if (rebind) scope[binding!] = new LocalBinding(bindingType!.Value, StructuredBindingKind.Let, null);
                        bool arrow = Take("->");
                        if (imperative)
                        {
                            var previousReturn = localReturn;
                            var scopeReturn = new LocalReturnScope("MATCH_VOID_ARM", IrValueType.Void, loopDepth);
                            localReturn = scopeReturn;
                            try
                            {
                                var (body, terminal) = Block(depth + 1);
                                completes |= !terminal || scopeReturn.HasExit;
                                arms.Add(new StructuredMatchArm(tags, literal, binding, bindingType, guard, body, null, wholeAlias));
                            }
                            finally { localReturn = previousReturn; }
                        }
                        else
                        {
                            bool braced = Take("{");
                            if (braced && !Take("return") && !Take("^"))
                                throw Error("MATCH_ARM_RETURN_REQUIRED: a value match block requires return or ^");
                            if (!braced && !arrow) throw Error("Expected a match arm block or '->'");
                            var value = ReadMatchStatementArm(depth + 1, result ?? context, writebackRoot);
                            if (value.Type is IrValueType.FixedArrayI64 or IrValueType.Void)
                                throw Error("MATCH_VALUE_ABI_UNSUPPORTED: match requires a supported scalar or tagged result");
                            result ??= value.Type;
                            Require(value, result.Value, "Match arms must return the same value type");
                            if (braced)
                            {
                                Expect(";");
                                Expect("}");
                            }
                            else Take(";");
                            arms.Add(new StructuredMatchArm(tags, literal, binding, bindingType, guard, null, value, wholeAlias));
                        }
                    }
                    finally { scopes.RemoveAt(scopes.Count - 1); }
                    Take(",");
                }
                if (Current.Text == "default") throw MatchDefaultError();
                if (!Take(end)) throw Error("MATCH_SYNTAX: expected 'on', 'is' or the end of match");
                if (uncovered != 0)
                    throw Error("MATCH_NON_EXHAUSTIVE: cover all tags with unguarded arms or add 'on _'");
                return new StructuredMatch(subject, arms.AsReadOnly(), result!.Value, completes);
            }
            finally { expectedExpressionType = context; }
        }

        // Scalar imperative switch: no new guest container, no local return scope.
        private StructuredMatch ReadScalarSwitch(int depth, bool explicitDo)
        {
            Budget(depth);
            var context = expectedExpressionType;
            expectedExpressionType = null;
            try
            {
                var subject = Expr(depth + 1);
                Require(subject, IrValueType.I64, "E_SWITCH_SUBJECT: scalar switch requires int");
                Expect("over");
                bool braced = Take("{");
                if (!braced && !explicitDo)
                    throw Error("E_SWITCH_SYNTAX: imperative switch requires do or braces");
                string end = braced ? "}" : "end";
                var arms = new List<StructuredMatchArm>();
                var seen = new HashSet<long>();
                bool fallback = false, completes = false;
                while (Current.Text != end)
                {
                    if (Current.Text.Length == 0 || Current.Text is "}" or "end")
                        throw Error("E_SWITCH_SYNTAX: mismatched switch delimiter");
                    if (fallback) throw Error("E_SWITCH_DEFAULT: default must be final");
                    if (++statements > MaxStatements || arms.Count >= 256)
                        throw Error("E_SWITCH_LIMIT: too many switch arms");
                    IReadOnlyList<long>? group = null;
                    StructuredExpr? guard = null;
                    MatchTags tags;
                    if (Take("default"))
                    {
                        fallback = true;
                        tags = MatchTags.Any;
                    }
                    else
                    {
                        Expect("case");
                        int start = index + (Current.Text == "-" ? 1 : 0);
                        bool literal = start + 1 < tokens.Count && tokens[start].Text.Length != 0 &&
                            Digit(tokens[start].Text[0]) && tokens[start + 1].Text is ":" or ",";
                        if (literal)
                        {
                            var labels = new List<long>();
                            do
                            {
                                if (labels.Count >= 64 || seen.Count >= 256)
                                    throw Error("E_SWITCH_LIMIT: too many integer labels");
                                long value = ReadMatchLiteral() ?? throw Error("E_SWITCH_LABEL: expected integer literal");
                                if (!seen.Add(value)) throw Error("E_SWITCH_LABEL: duplicate integer label");
                                labels.Add(value);
                            } while (Take(","));
                            group = labels.AsReadOnly();
                            tags = 0;
                        }
                        else
                        {
                            guard = Expr(depth + 1);
                            static bool Scalar(StructuredExpr value) => value is StructuredInt or StructuredRead ||
                                value is StructuredNegate { Value: StructuredInt };
                            if (guard is not StructuredBinary comparison ||
                                comparison.Operator is not (StructuredOperator.EqualI64 or StructuredOperator.NotEqualI64 or
                                    StructuredOperator.LessThanI64 or StructuredOperator.LessThanOrEqualI64 or
                                    StructuredOperator.GreaterThanI64 or StructuredOperator.GreaterThanOrEqualI64) ||
                                !Scalar(comparison.Left) || !Scalar(comparison.Right))
                                throw Error("E_SWITCH_PREDICATE: expected scalar integer comparison");
                            Require(guard, IrValueType.Bool, "E_SWITCH_PREDICATE: expected bool");
                            tags = MatchTags.Any;
                        }
                    }
                    Expect(":");
                    scopes.Add(new Dictionary<string, LocalBinding>(StringComparer.Ordinal));
                    localTypeScopes.Add(new HashSet<string>(StringComparer.Ordinal));
                    aggregateScopes.Add(new Dictionary<string, StaticAggregate>(StringComparer.Ordinal));
                    namedAggregateScopes.Add(new Dictionary<string, NamedAggregateType>(StringComparer.Ordinal));
                    try
                    {
                        var body = new List<StructuredStmt>();
                        bool terminal = false;
                        while (Current.Text != end && Current.Text is not ("case" or "default"))
                        {
                            if (Current.Text.Length == 0 || Current.Text is "}" or "end")
                                throw Error("E_SWITCH_SYNTAX: mismatched switch delimiter");
                            if (terminal) throw Error("E_SWITCH_RETURN: unreachable statement");
                            if (++statements > MaxStatements) throw Error("E_SWITCH_LIMIT: statement budget exceeded");
                            var (statement, returns) = Statement(depth + 1);
                            body.Add(statement);
                            terminal = returns;
                        }
                        if (body.Count == 0) throw Error("E_SWITCH_SYNTAX: empty arm");
                        completes |= !terminal;
                        arms.Add(new StructuredMatchArm(tags, null, null, null, guard,
                            body.AsReadOnly(), null, LiteralGroup: group));
                    }
                    finally
                    {
                        scopes.RemoveAt(scopes.Count - 1);
                        localTypeScopes.RemoveAt(localTypeScopes.Count - 1);
                        aggregateScopes.RemoveAt(aggregateScopes.Count - 1);
                        namedAggregateScopes.RemoveAt(namedAggregateScopes.Count - 1);
                    }
                }
                Expect(end);
                if (!fallback || seen.Count == 0)
                    throw Error("E_SWITCH_DEFAULT: requires integer case and final default");
                return new StructuredMatch(subject, arms.AsReadOnly(), IrValueType.Void, completes, IsSwitch: true);
            }
            finally { expectedExpressionType = context; }
        }

        private long? ReadMatchLiteral()
        {
            bool negative = Take("-");
            var token = Current;
            if (!negative && (token.Text.Length == 0 || !Digit(token.Text[0]))) return null;
            string digits = token.Text.Replace("_", "", StringComparison.Ordinal);
            string literal = negative ? "-" + digits : digits;
            if (!long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value))
                throw Error("Match literal is outside signed int range");
            index++;
            return value;
        }

        private FormatException MatchDefaultError() =>
            Error("MATCH_DEFAULT_BACKEND_UNSUPPORTED: use 'on _' for a fallback arm");

        private (MatchTags Tags, string? Binding, IrValueType? BindingType) ReadMatchPattern(IrValueType subject)
        {
            if (Current.Text == "default") throw MatchDefaultError();
            if (Take("is"))
            {
                string type = Current.Text;
                if (type is not ("int" or "bool"))
                    throw Error("MATCH_TYPE_PATTERN_UNSUPPORTED: only statically proven int/bool type patterns are supported");
                index++;
                var expected = type == "int" ? IrValueType.I64 : IrValueType.Bool;
                if (subject != expected)
                    throw Error("MATCH_PATTERN_TYPE: type pattern is not statically proven for this subject");
                if (Current.Text == "as")
                    throw Error("MATCH_TYPE_PATTERN_UNSUPPORTED: type pattern bindings require dedicated lowering");
                return (MatchTags.Any, null, null);
            }
            if (Take("_")) return (MatchTags.Any, null, null);
            if (subject == IrValueType.Bool)
            {
                if (Take("true")) return (MatchTags.Positive, null, null);
                if (Take("false")) return (MatchTags.Negative, null, null);
            }
            if (subject == IrValueType.OptionI64)
            {
                if (Take("None")) return (MatchTags.Negative, null, null);
                if (Take("Some")) return ReadMatchPayload(MatchTags.Positive, IrValueType.I64);
            }
            if (subject.IsResult())
            {
                if (Take("Ok")) return ReadMatchPayload(MatchTags.Positive, subject.Payload());
                if (Take("Err"))
                    return ReadMatchPayload(MatchTags.Negative, subject switch
                    {
                        IrValueType.ResultI64Text => IrValueType.GuestText,
                        IrValueType.ResultI64TextOrError => null,
                        _ => IrValueType.GuestError
                    }, allowEmpty: true);
            }
            // Only constructor names have payloads. A bare ordinary identifier
            // is an irrefutable binding for the complete, already checked value.
            if (Current.Text is "Some" or "None" or "Ok" or "Err" or "true" or "false" or "structural" or "on" or "when")
                throw Error("MATCH_PATTERN_TYPE: pattern does not match the scrutinee type");
            return (MatchTags.Any, Name(), subject);
        }

        private (MatchTags Tags, string? Binding, IrValueType? BindingType) ReadMatchPayload(
            MatchTags tags, IrValueType? type, bool allowEmpty = false)
        {
            Expect("(");
            if (allowEmpty && Take(")")) return (tags, null, null);
            if (Take("_"))
            {
                Expect(")");
                return (tags, null, null);
            }
            if (type is null) throw Error("MATCH_UNION_BINDER_UNSUPPORTED: the Err union needs a typed union ABI");
            string binding = Name();
            Expect(")");
            return (tags, binding, type);
        }
    }
}
