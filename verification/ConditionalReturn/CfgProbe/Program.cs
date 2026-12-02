using Ores.Net.Compiler;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static VerifiedCfgFunction Lower(string source)
    => (OresStructuredCfgLowering.TryLowerProductionModule(source)
        ?? throw new InvalidOperationException("Production route missed conditional return")).Main;

foreach (string marker in new[] { "^?", "return?", "^?=42", "return?=42" })
    _ = Lower("pub fnc main(): int { " + marker + " 42; return 1; }");
Require(OresStructuredCfgLowering.TryLowerProductionModule(
    "pub fnc main(): int { /* return? */ return 42; }") is null, "Comment routed as marker");
_ = Lower("pub fnc main(): int { return true ? 42 : 7; }");
_ = Lower("pub fnc main(): int { ^ true ? 0 : 42; }");
Require(OresStructuredCfgLowering.TryLowerProductionModule(
    "pub fnc main(): int { return /* ? */ 42; }") is null, "Comment punctuation routed as ternary");

for (int count = 1; count <= 64; ++count)
{
    string selectors = string.Join(",", Enumerable.Range(0, count));
    var cfg = Lower("pub fnc main(): int { let int x = 40; return?=[" +
        selectors + "] x + 2; return 1; }");
    var ops = cfg.Blocks.SelectMany(b => b.Instructions).ToArray();
    var saved = ops.Single(op => op.Opcode == CfgOpcode.CheckedAdd);
    var eq = ops.Where(op => op.Opcode == CfgOpcode.EqualI64).ToArray();
    Require(eq.Length == count && eq.All(op => op.Left == saved.ResultId), "Selector did not use one saved SSA value");
    Require(ops.Count(op => op.Opcode == CfgOpcode.XorBool) == count - 1, "Unexpected membership fold");
    Require(cfg.Blocks.Count <= 8, "Selector CFG block budget scales with list length");
    Require(cfg.Blocks.Any(b => b.Terminator is CfgReturn ret && ret.ValueId == saved.ResultId),
        "Approval did not return original saved value");
}
Console.WriteLine("CONDITIONAL_CFG_PASS sizes=1..64 routes=4 operand_saved_once=true");
