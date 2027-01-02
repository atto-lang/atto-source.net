using System.Globalization;
using System.Text.Json;

namespace Ores.Net.Compiler;

// `define const int limit = 5;`, also with `as`, in a file or a module (atto-spec
// language/file-module-const-v1.md). The compiler computes each value and writes it
// where the constant is used, so a constant works wherever a literal does. Only
// `std.env.read_env("KEY")` has its value when the program starts. Every use of such
// a constant looks in the runtime's copy of the environment, which never changes.
public static partial class OresStructuredParser
{
    /// <summary>Writes `define const int x as 5;` with `=`, because `as` otherwise opens a body that has an `end`.</summary>
    private static void WriteConstantsWithEquals(List<Token> all, int at)
    {
        for (; all[at].Text.Length != 0; at++)
        {
            if (!AtConstant(all, at)) continue;
            while (all[at].Text is not (";" or "=" or "as" or "")) at++;
            if (all[at].Text == "as") all[at] = all[at] with { Text = "=" };
            if (all[at].Text.Length == 0) return;
        }
    }

    /// <summary>At the word `const` of a declaration.</summary>
    private static bool AtConstant(List<Token> all, int at) => at > 0 && all[at].Text == "const" &&
        (all[at - 1].Text == "define" || at > 1 && all[at - 1].Text == "pub" && all[at - 2].Text == "define");

    /// <summary>The index after a constant that is declared here, before any module of the file.</summary>
    private static int? ConstantEnd(List<Token> all, int at)
    {
        if (all[at].Text is "pub" or "internal") at++;
        if (all[at].Text != "define") return null;
        at += all[at + 1].Text == "pub" ? 2 : 1;
        if (all[at].Text != "const") return null;
        while (all[at].Text is not (";" or "")) at++;
        return all[at].Text == ";" ? at + 1 : null;
    }

    private sealed partial class NominalSourceReader
    {
        private const int MaxConstantText = 64 * 1024;

        private enum Visibility { File, Namespace, Public }

        private sealed class Constant(string name, SourceScope scope, Visibility visible, int at)
        {
            internal string Name { get; } = name;
            internal SourceScope Scope { get; } = scope;
            internal Visibility Visible { get; } = visible;
            /// <summary>The token after the word `const`.</summary>
            internal int At { get; } = at;
            internal bool Started { get; set; }
            internal Known? Value { get; set; }
        }

        /// <summary>A long, a double, a bool or a string; or the name of a variable that is read at the start.</summary>
        private sealed record Known(NominalType Type, object Content, bool AtStart = false);

        private readonly Dictionary<string, Constant> constants = new(StringComparer.Ordinal);
        // The scopes that are a module. What such a scope does not publish stays in it.
        private readonly HashSet<SourceScope> moduleScopes = [];

        private FormatException ConstantError(string message) => Error("CONST", message);
        private FormatException ConstantOverflow() => ConstantError("E_CONST_OVERFLOW: the value does not fit in an int");

        // Collected before other declarations, so a name can be used before its declaration.
        private void DiscoverConstants()
        {
            foreach (SourceScope scope in sourceScopes)
            {
                SwitchScope(scope);
                int braces = 0;
                for (int at = 0; at + 1 < tokens.Count; at++)
                {
                    if (tokens[at].Text == "module" && at > 0 && tokens[at - 1].Text is "define" or "pub") moduleScopes.Add(scope);
                    braces += tokens[at].Text == "{" ? 1 : tokens[at].Text == "}" ? -1 : 0;
                    if (braces != 0) continue;
                    string before = at == 0 ? "" : tokens[at - 1].Text;
                    if (!AtConstant(tokens, at)) continue;
                    int define = tokens[at - 1].Text == "define" ? at - 1 : at - 2;
                    string word = define == 0 ? "" : tokens[define - 1].Text;
                    Visibility visible = define != at - 1 || word == "pub" ? Visibility.Public
                        : word == "internal" ? Visibility.File : Visibility.Namespace;
                    index = at + 1;
                    if (Current.Text == "mut") throw ConstantError("E_GLOBAL_MUTABLE: a top-level constant cannot be `mut`");
                    while (index + 1 < tokens.Count && tokens[index + 1].Text is not (":" or "=" or ";" or "")) index++;
                    string name = Name();
                    if (name is "main" or "self" or "state" or "stdio" or "double" or "f64")
                        throw ConstantError($"E_CONST: {name} cannot name a constant");
                    if (!constants.TryAdd(scope.Canonical(name), new Constant(name, scope, visible, at + 1)))
                        throw Error("DUPLICATE", "E_DUPLICATE: const " + name);
                }
            }
        }

        // The whole declaration, at the word `const`.
        private void SkipConstant()
        {
            while (Current.Text != ";")
            {
                if (Current.Text.Length == 0) throw Error("SYNTAX", "expected ';' after a constant");
                index++;
            }
            Expect(";");
        }

        // A constant that nothing uses has to be right as well.
        private void CheckConstants()
        {
            foreach (var (key, constant) in constants)
            {
                SwitchScope(constant.Scope, constant.At);
                if (KindOf(key, withConstants: false) is not null || aliases.ContainsKey((constant.Scope, constant.Name)) ||
                    constant.Scope.Imports.ContainsKey(constant.Name))
                    throw Error("DUPLICATE", "E_DUPLICATE: const " + constant.Name);
                ValueOf(constant);
            }
        }

        /// <summary>The constant that `name` is here, or null if it is something else or a local of that name is nearer.</summary>
        private Constant? ConstantNamed(string name)
        {
            if (constants.Count == 0 || scopes.Any(scope => scope.ContainsKey(name))) return null;
            if (constants.TryGetValue(currentScope.Canonical(name), out Constant? own)) return own;
            return currentScope.Imports.TryGetValue(name, out ResolvedSourceImport? imported) && imported.Import.Kind == "const"
                ? ConstantOf(sourceByIdentity[imported.TargetIdentity], imported.Import.ExportedName ?? name) : null;
        }

        // A file without a header belongs to the namespace of its folder.
        private string NamespaceOf(SourceScope scope)
        {
            string file = scope.Unit.Identity;
            return SourceNamespace(file) ?? "folder:" + file[..(file.LastIndexOf('/') + 1)];
        }

        /// <summary>The constant of another file or module.</summary>
        private Constant? ConstantOf(SourceScope target, string name)
        {
            if (!constants.TryGetValue(target.Canonical(name), out Constant? constant)) return null;
            bool visible = constant.Visible == Visibility.Public || constant.Visible == Visibility.Namespace &&
                !moduleScopes.Contains(target) && NamespaceOf(target) == NamespaceOf(currentScope);
            return visible ? constant : throw Error("VISIBILITY", "E_PRIVATE: private const " + name);
        }

        /// <summary>The constant whose name is here, also as `module.name`, and how many tokens that name has. Nothing is read.</summary>
        private Constant? ConstantAhead(out int length)
        {
            length = 1;
            if (constants.Count == 0 || index > 0 && tokens[index - 1].Text == ".") return null;
            if (tokens[index + 1].Text != "." || !currentScope.Imports.TryGetValue(Current.Text, out ResolvedSourceImport? imported) ||
                !imported.Import.Qualifies || scopes.Any(scope => scope.ContainsKey(Current.Text))) return ConstantNamed(Current.Text);
            length = 3;
            return ConstantOf(sourceByIdentity[imported.TargetIdentity], tokens[index + 2].Text);
        }

        /// <summary>Reads the name of a constant and gives its value.</summary>
        private Value UseConstant(Constant constant, int length)
        {
            if (indexObserver is not null) ConstantInIndex(constant, index, index + length);
            index += length;
            if (Current.Text == "(") throw ConstantError($"E_CONST: {constant.Name} is not a function");
            Known known = ValueOf(constant);
            return new Value(known.Type, Access.Value, ConstantCode(known));
        }

        private void RefuseConstantTarget()
        {
            if (ConstantAhead(out int length) is { } constant && tokens[index + length].Text is not ("." or "("))
                throw ConstantError($"E_ASSIGN_CONST: {constant.Name} is a constant, so it cannot be assigned");
        }

        private static string ConstantCode(Known known) => known switch
        {
            { AtStart: true } => $"Ores.Net.Runtime.Http.SourceProcessLaunch.ReadConstant({Quoted((string)known.Content)})",
            { Content: long.MinValue } => "long.MinValue",
            { Content: long number } => number < 0 ? $"({number.ToString(CultureInfo.InvariantCulture)}L)" : number.ToString(CultureInfo.InvariantCulture) + "L",
            { Content: double.PositiveInfinity } => "double.PositiveInfinity",
            { Content: double.NegativeInfinity } => "double.NegativeInfinity",
            { Content: double real } => double.IsNaN(real) ? "double.NaN" : $"({real.ToString("R", CultureInfo.InvariantCulture)}D)",
            { Content: bool truth } => truth ? "true" : "false",
            _ => Quoted((string)known.Content)
        };

        private static string Quoted(string text) => "\"" + JsonEncodedText.Encode(text) + "\"";

        private Known ValueOf(Constant constant)
        {
            if (constant.Value is { } ready) return ready;
            if (constant.Started) throw ConstantError($"E_CONST_CYCLE: the value of {constant.Name} depends on itself");
            if (depth > MaxDepth) throw Error("LIMIT", "constants that depend on each other");
            constant.Started = true;
            var (scope, at, arguments) = (currentScope, index, typeArguments);
            depth++;
            try
            {
                typeArguments = null;
                SwitchScope(constant.Scope, constant.At);
                constant.Value = ReadConstant(constant.Name);
            }
            finally
            {
                depth--;
                typeArguments = arguments;
                SwitchScope(scope, at);
            }
            return constant.Value;
        }

        private Known ReadConstant(string name)
        {
            // `const limit: int = 5`, `const limit = 5` or `const int limit = 5`.
            NominalType? declared = null;
            if (tokens[index + 1].Text is ":" or "=")
            {
                index++;
                if (Take(":")) declared = ReadType();
            }
            else
            {
                declared = ReadType();
                Name();
            }
            if (declared is not null && declared != Int && declared != Double && declared != Bool && declared != Text)
                throw ConstantError($"E_CONST_TYPE: {name} must be an int, a double, a bool or a String");
            Expect("=");
            Known value;
            if (AtReadEnvironment())
            {
                if (declared is not null && declared != Text)
                    throw ConstantError($"E_CONST_TYPE: {name} is declared {Described(declared)}, but an environment variable is a String");
                index += Current.Text == "os" ? 3 : 5;
                Expect("(");
                if (Current.Text == ")") throw ConstantError("E_CONST: read_env takes the name of one environment variable");
                Known variable = Fold(0, runs: true);
                if (variable.Type != Text)
                    throw ConstantError($"E_CONST_TYPE: the name of an environment variable is a String, not {Described(variable.Type)}");
                if (Current.Text == ",") throw ConstantError("E_CONST: read_env takes the name of one environment variable");
                Expect(")");
                value = variable with { AtStart = true };
                if (Current.Text != ";") throw OnlyTheWholeValue();
            }
            else value = Fold(0, runs: true);
            Expect(";");
            if (declared is not null && declared != value.Type)
                throw ConstantError($"E_CONST_TYPE: {name} is declared {Described(declared)}, but its value is {Described(value.Type)}");
            return value;
        }

        private FormatException OnlyTheWholeValue() => ConstantError("E_CONST: read_env can only be the whole value of a constant");

        // `std.env.read_env` or `os.read_env`, unless the program has something else of that first name.
        private bool AtReadEnvironment()
        {
            string root = Current.Text;
            bool named = root == "os" && Follows(".", "read_env") || root == "std" && Follows(".", "env", ".", "read_env");
            return named && !currentScope.Imports.ContainsKey(root) && !constants.ContainsKey(currentScope.Canonical(root)) &&
                KindOf(currentScope.Canonical(root)) is null && !scopes.Any(scope => scope.ContainsKey(root));
        }

        private bool Follows(params string[] words)
        {
            for (int at = 0; at < words.Length; at++)
                if (index + 1 + at >= tokens.Count || tokens[index + 1 + at].Text != words[at]) return false;
            return true;
        }

        /// <summary>`os.read_env(name)` as an ordinary call. It never fails.</summary>
        private Value ReadEnvironmentCall()
        {
            index += Current.Text == "os" ? 3 : 5;
            string name = Arguments([new Parameter("name", Text, ParameterMode.Value)]);
            return new Value(Text, Access.Value, $"Ores.Net.Runtime.Http.SourceProcessLaunch.ReadConstant({name})");
        }

        private static string Described(NominalType type) => type == Int ? "an int" : type == Double ? "a double" : type == Bool ? "a bool" : "a String";

        // A part that does not run gives some value of its type, on which no operator fails.
        private static Known Sample(Known value) => value with
        {
            Content = value.Content switch { long => 1L, double => 1.0, bool => true, _ => "" }
        };

        private Known Fold(int precedence, bool runs)
        {
            if (++depth > MaxDepth) throw Error("LIMIT", "expression nesting");
            try
            {
                Known left = FoldOperand(runs);
                while (ConstantOperator() is { } op && OperatorPriority(op) is int priority && priority > precedence)
                {
                    index += op is "<<<" or ">>>" ? 3 : 1;
                    bool decided = op == "&&" && left.Content is false || op == "||" && left.Content is true;
                    left = FoldBinary(op, left, Fold(priority, runs && !decided));
                    if (!runs) left = Sample(left);
                }
                if (precedence != 0 || !Take("?")) return left;
                return FoldChoice(left, ":", null, runs);
            }
            finally { depth--; }
        }

        private string ConstantOperator() => NominalOperator() switch { "and" => "&&", "or" => "||", "xor" => "^^", "is" => "", var op => op };

        private Known FoldChoice(Known test, string between, string? end, bool runs)
        {
            if (test.Content is not bool chosen) throw ConstantError("E_CONST_TYPE: the test of an `if` is a bool");
            Known yes = Fold(0, runs && chosen);
            Known no;
            if (Take("elif") || Take("elseif"))
            {
                Known next = Fold(0, runs && !chosen);
                Expect("then");
                no = FoldChoice(next, between, end, runs && !chosen);
            }
            else
            {
                Expect(between);
                no = Fold(0, runs && !chosen);
                if (end is not null) Expect(end);
            }
            if (yes.Type != no.Type) throw ConstantError("E_CONST_TYPE: both values of an `if` have the same type");
            return chosen ? yes : no;
        }

        private Known FoldOperand(bool runs)
        {
            if (Take("("))
            {
                Known inner = Fold(0, runs);
                Expect(")");
                return inner;
            }
            if (Take("if"))
            {
                Known test = Fold(0, runs);
                Expect("then");
                return FoldChoice(test, "else", "fi", runs);
            }
            if (Take("true")) return new Known(Bool, true);
            if (Take("false")) return new Known(Bool, false);
            if (Current.Text is "-" or "~" or "!" or "not")
            {
                string op = Current.Text;
                index++;
                // The lowest int has no positive counterpart.
                if (op == "-" && Current.Text.Replace("_", "", StringComparison.Ordinal) == "9223372036854775808")
                {
                    index++;
                    return new Known(Int, long.MinValue);
                }
                Known operand = FoldOperand(runs);
                return (op, operand.Content) switch
                {
                    ("-", long.MinValue) => throw ConstantOverflow(),
                    ("-", long number) => operand with { Content = -number },
                    ("-", double number) => operand with { Content = -number },
                    ("~", long number) => operand with { Content = ~number },
                    ("!" or "not", bool truth) => operand with { Content = !truth },
                    _ => throw ConstantError($"E_CONST_TYPE: {op} cannot be used on {Described(operand.Type)} in a constant")
                };
            }
            if (ReadDouble(out string? real))
                return new Known(Double, double.Parse(real!.TrimEnd('D'), NumberStyles.Float, CultureInfo.InvariantCulture));
            if (Current.Text.Length != 0 && char.IsAsciiDigit(Current.Text[0]))
            {
                string digits = Current.Text.Replace("_", "", StringComparison.Ordinal);
                if (!digits.All(char.IsAsciiDigit)) throw ConstantError("E_CONST: a number in a constant is an int or a double");
                if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long number)) throw ConstantOverflow();
                index++;
                return new Known(Int, number);
            }
            if (Current.Text.StartsWith('"'))
            {
                using JsonDocument text = JsonDocument.Parse(ReadTextLiteral());
                return ShortText(text.RootElement.GetString()!);
            }
            if (AtReadEnvironment()) throw OnlyTheWholeValue();
            if (ConstantAhead(out int length) is { } other && tokens[index + length].Text != ".")
            {
                index += length;
                if (Current.Text == "(") throw ConstantError($"E_CONST: {other.Name} is not a function");
                Known known = ValueOf(other);
                if (known.AtStart)
                    throw ConstantError($"E_CONST: {other.Name} has its value when the program starts, so no other constant can use it");
                return runs ? known : Sample(known);
            }
            if (PortableUnicodeIdentifier.IsName(Current.Text) && !ModuleKeywords.Contains(Current.Text) && Current.Text != "new" && tokens[index + 1].Text is not ("(" or "." or "<"))
                throw ConstantError("E_UNBOUND: no constant " + Current.Text);
            throw ConstantError("E_CONST: the value of a constant is made of literals, other constants and operators");
        }

        private Known ShortText(string text) => System.Text.Encoding.UTF8.GetByteCount(text) <= MaxConstantText ? new Known(Text, text)
            : throw ConstantError("E_CONST: the text of a constant is too long");

        private Known FoldBinary(string op, Known left, Known right)
        {
            FormatException Wrong() => ConstantError($"E_CONST_TYPE: {op} cannot be used on {Described(left.Type)} and {Described(right.Type)} in a constant");
            bool equal = op is "==" or "eq", differs = op is "!=" or "!eq" or "neq";
            switch (left.Content, right.Content)
            {
                case (long a, long b) when op != "/":
                    return FoldInteger(op, a, b) ?? throw Wrong();
                case (bool a, bool b):
                    return new Known(Bool, equal ? a == b : differs || op == "^^" ? a != b : op == "&&" ? a && b : op == "||" ? a || b : throw Wrong());
                case (string a, string b):
                    return op == "+" ? ShortText(a + b) : new Known(Bool, equal ? a == b : differs ? a != b : throw Wrong());
                case (long or double, long or double):
                    break;
                default:
                    throw Wrong();
            }
            double Number(Known side) => side.Content is long number ? number : (double)side.Content;
            double x = Number(left), y = Number(right);
            switch (op)
            {
                case "+": return new Known(Double, x + y);
                case "-": return new Known(Double, x - y);
                case "*": return new Known(Double, x * y);
                case "/": return new Known(Double, x / y);
            }
            bool result = equal ? x == y : differs ? x != y : op switch { "<" => x < y, "<=" => x <= y, ">" => x > y, ">=" => x >= y, _ => throw Wrong() };
            // The conversion of a large int could change the answer.
            bool Exact(Known side) => side.Content is not long number || number is >= -(1L << 53) and <= 1L << 53;
            return Exact(left) && Exact(right) ? new Known(Bool, result)
                : throw ConstantError("E_CONST_TYPE: this int is too large to compare with a double");
        }

        private Known? FoldInteger(string op, long a, long b)
        {
            int Shift() => b is >= 0 and <= 63 ? (int)b : throw ConstantError("E_CONST_OVERFLOW: a shift is by 0 to 63 bits");
            try
            {
                object? result = op switch
                {
                    "+" => checked(a + b),
                    "-" => checked(a - b),
                    "*" => checked(a * b),
                    "&" => a & b,
                    "|" => a | b,
                    "^^" => a ^ b,
                    "<<<" => a << Shift(),
                    ">>>" => a >>> Shift(),
                    "ashr" => a >> Shift(),
                    "==" or "eq" => a == b,
                    "!=" or "!eq" or "neq" => a != b,
                    "<" => a < b,
                    "<=" => a <= b,
                    ">" => a > b,
                    ">=" => a >= b,
                    _ => null
                };
                return result is null ? null : new Known(result is bool ? Bool : Int, result);
            }
            catch (OverflowException) { throw ConstantOverflow(); }
        }
    }
}
