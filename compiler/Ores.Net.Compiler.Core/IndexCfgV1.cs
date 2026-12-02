using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ores.Net.Compiler;

// Separate host-only evidence format: projection of the actual verified CFG,
// not source reconstruction and not a certificate of native lowering.
public static class IndexCfgV1
{
    private static string Type(IrValueType t) => t switch
    {
        IrValueType.I64 => "int", IrValueType.Bool => "bool",
        _ => throw new FormatException("Unsupported CFG evidence type")
    };

    public static string Emit(string source, string unit)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(unit);
        var utf8 = new UTF8Encoding(false, true);
        if (unit.Length == 0 || unit.Any(c => char.IsControl(c) || c == ':' || c == '\\') ||
            unit.Split('/').Any(p => p is "" or "." or ".."))
            throw new FormatException("Invalid CFG logical unit");
        // Match the bounded logical-unit profile of Java, JS and Cranelift
        // CFG exporters, without changing declaration-facts path semantics.
        try
        {
            if (!unit.EndsWith(".atto", StringComparison.Ordinal) || utf8.GetByteCount(unit) > 1024)
                throw new FormatException("Invalid CFG logical unit");
        }
        catch (EncoderFallbackException ex)
        {
            throw new FormatException("Invalid CFG logical unit encoding", ex);
        }
        if (source.Length > 1_048_576 || source.StartsWith('\uFEFF') || source.Contains('\0'))
            throw new FormatException("Invalid CFG source");
        var bytes = utf8.GetBytes(source);
        if (bytes.Length > 1_048_576) throw new FormatException("CFG source exceeds byte limit");
        var program = OresStructuredParser.ParseIndexDeclarationProfile(source, allowScalarComparisons: true);
        var module = OresStructuredCfgLowering.LowerModule(program);
        using var stream = new MemoryStream();
        using var j = new Utf8JsonWriter(stream);
        void Ids(string name, IReadOnlyList<int> ids)
        {
            j.WriteStartArray(name); foreach (int id in ids) j.WriteNumberValue(id); j.WriteEndArray();
        }
        void Edge(string name, string target, IReadOnlyList<int> args)
        {
            j.WriteStartObject(name); j.WriteString("target", target); Ids("args", args); j.WriteEndObject();
        }
        j.WriteStartObject();
        j.WriteString("schema", "atto-index-scalar-cfg-v1");
        j.WriteString("producer", "atto-source.net");
        j.WriteString("unit", unit);
        j.WriteString("source_sha256", Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        j.WriteString("scope", "normal-flow-scalar-ssa");
        j.WriteStartArray("functions");
        foreach (var fn in module.Helpers.Append(module.Main))
        {
            j.WriteStartObject(); j.WriteString("name", fn.Name); j.WriteString("ret", Type(fn.ResultType));
            j.WriteString("entry", fn.Entry); j.WriteStartArray("params");
            foreach (var type in fn.Parameters) j.WriteStringValue(Type(type));
            j.WriteEndArray(); j.WriteStartArray("blocks");
            foreach (var b in fn.Blocks)
            {
                if (b.OverflowTarget is not null) throw new FormatException("Exceptional CFG edges outside evidence scope");
                j.WriteStartObject(); j.WriteString("id", b.Name);
                j.WriteStartArray("params");
                foreach (var p in b.Parameters)
                {
                    j.WriteStartObject(); j.WriteNumber("id", p.Id); j.WriteString("type", Type(p.Type)); j.WriteEndObject();
                }
                j.WriteEndArray(); j.WriteStartArray("ops");
                foreach (var op in b.Instructions)
                {
                    if (op.TextOperand is not null || op.Opcode is not (
                        CfgOpcode.ConstantI64 or CfgOpcode.ConstantBool or CfgOpcode.Argument or
                        CfgOpcode.CheckedAdd or CfgOpcode.CheckedSubtract or CfgOpcode.CheckedMultiply or
                        CfgOpcode.CheckedDivide or CfgOpcode.EqualI64 or CfgOpcode.NotEqualI64 or
                        CfgOpcode.LessThanI64 or CfgOpcode.GreaterThanI64 or CfgOpcode.LessThanOrEqualI64 or
                        CfgOpcode.GreaterThanOrEqualI64 or CfgOpcode.EqualBool or CfgOpcode.NotEqualBool or
                        CfgOpcode.XorBool or CfgOpcode.BoolNot or CfgOpcode.Call))
                        throw new FormatException("Unsupported scalar CFG opcode");
                    j.WriteStartObject(); j.WriteNumber("id", op.ResultId); j.WriteString("type", Type(op.Type));
                    j.WriteString("op", op.Opcode.ToString());
                    if (op.Left is int left) j.WriteNumber("left", left);
                    if (op.Right is int right) j.WriteNumber("right", right);
                    if (op.I64Constant is long integer) j.WriteString("integer", integer.ToString(CultureInfo.InvariantCulture));
                    if (op.BoolConstant is bool boolean) j.WriteBoolean("boolean", boolean);
                    if (op.Target is string target) j.WriteString("target", target);
                    if (op.Arguments is not null) Ids("args", op.Arguments);
                    j.WriteEndObject();
                }
                j.WriteEndArray(); j.WriteStartObject("term");
                switch (b.Terminator)
                {
                    case CfgReturn r:
                        j.WriteString("op", "return"); j.WriteNumber("value", r.ValueId); break;
                    case CfgJump jump:
                        j.WriteString("op", "jump"); Edge("edge", jump.Target, jump.Arguments); break;
                    case CfgBranch branch:
                        j.WriteString("op", "branch"); j.WriteNumber("condition", branch.Condition);
                        Edge("yes", branch.TrueTarget, branch.TrueArguments); Edge("no", branch.FalseTarget, branch.FalseArguments); break;
                    default: throw new FormatException("Unsupported scalar CFG terminator");
                }
                j.WriteEndObject(); j.WriteEndObject();
            }
            j.WriteEndArray(); j.WriteEndObject();
        }
        j.WriteEndArray(); j.WriteEndObject(); j.Flush();
        return utf8.GetString(stream.ToArray());
    }
}
