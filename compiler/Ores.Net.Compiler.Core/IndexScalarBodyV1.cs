using System.Globalization;
using System.Text.Json;

namespace Ores.Net.Compiler;

// Only checked, single-return integer bodies. No partial row publication.
internal static class IndexScalarBodyV1
{
    private sealed class OutsideProfile : Exception { }
    private static string Key(string name, int arity) => name + "/" + arity.ToString(CultureInfo.InvariantCulture);

    internal static List<Action<Utf8JsonWriter>>? Project(string name, IrValueType result,
        IReadOnlyList<StructuredParameter> parameters, IReadOnlyList<StructuredStmt> body,
        IReadOnlyDictionary<string, StructuredFunction> declarations)
    {
        if (result != IrValueType.I64 || parameters.Any(p => p.Type != IrValueType.I64) ||
            body.Count != 1 || body[0] is not StructuredReturn ret) return null;
        string id = Key(name, parameters.Count);
        var rows = new List<Action<Utf8JsonWriter>>();
        var bindings = parameters.ToDictionary(p => p.Name, p => id + "#" + p.Name + "@0", StringComparer.Ordinal);
        int visited = 0;
        void Row(string kind, Action<Utf8JsonWriter> fields)
        {
            if (rows.Count >= 4096) throw new OutsideProfile();
            rows.Add(j => {
                j.WriteString("kind", kind); j.WriteString("fn", id);
                fields(j); j.WriteNumber("line", 0); j.WriteNumber("col", 0); j.WriteNull("guard");
            });
        }
        void Flow(string dst, string src, string rel) => Row("flow", j => {
            j.WriteString("dst", dst); j.WriteString("src", src); j.WriteString("rel", rel);
        });
        List<string> Reads(StructuredExpr expr, int depth = 0)
        {
            if (depth > 32 || ++visited > 4096 || expr.Type != IrValueType.I64) throw new OutsideProfile();
            switch (expr)
            {
                case StructuredInt: return new();
                case StructuredRead read when bindings.TryGetValue(read.Name, out var binding):
                    Row("ref", j => { j.WriteString("binding", binding); j.WriteString("access", "read"); });
                    return new() { binding };
                case StructuredNegate neg: return Reads(neg.Value, depth + 1);
                case StructuredBinary bin when bin.Operator is StructuredOperator.Add or StructuredOperator.Subtract or StructuredOperator.Multiply:
                    var left = Reads(bin.Left, depth + 1);
                    foreach (var key in Reads(bin.Right, depth + 1))
                        if (!left.Contains(key, StringComparer.Ordinal)) left.Add(key);
                    return left;
                default: throw new OutsideProfile();
            }
        }
        try
        {
            if (ret.Value is StructuredCall call)
            {
                if (!declarations.TryGetValue(call.Name, out var target) ||
                    target.ResultType != IrValueType.I64 || target.Parameters.Any(p => p.Type != IrValueType.I64) ||
                    call.Arguments.Count != target.Parameters.Count) return null;
                string callee = Key(target.Name, target.Parameters.Count);
                var args = new List<(List<string> Reads, bool Direct)>();
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    var arg = call.Arguments[i];
                    var keys = Reads(arg);
                    bool direct = arg is StructuredRead;
                    foreach (string key in keys) Flow(callee + "#param" + i.ToString(CultureInfo.InvariantCulture),
                        key, direct ? "PASSED_AS" : "PASSED_DERIVED");
                    args.Add((keys, direct));
                }
                Row("call", j => {
                    j.WriteString("callee", callee); j.WriteString("call_kind", "call"); j.WriteString("certainty", "EXACT");
                    j.WriteStartArray("args");
                    foreach (var arg in args)
                    {
                        j.WriteStartObject(); j.WriteStartArray("reads");
                        foreach (string key in arg.Reads) j.WriteStringValue(key);
                        j.WriteEndArray(); j.WriteBoolean("direct", arg.Direct); j.WriteEndObject();
                    }
                    j.WriteEndArray();
                });
                Flow(id + "#return", callee + "#return", "RETURNED_FROM");
            }
            else foreach (string key in Reads(ret.Value))
                Flow(id + "#return", key, ret.Value is StructuredRead ? "COPIED_FROM" : "DERIVED_FROM");
            return rows;
        }
        catch (OutsideProfile) { return null; }
    }
}
