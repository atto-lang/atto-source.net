using System.Text;
using Ores.Net.Runtime;

internal static class FiniteOntologyTests
{
    private const string Header = "ATTO-ONTOLOGY-FINITE/1\n";

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Finite ontology: " + message);
    }

    private static FiniteOntologyResult Evaluate(string rows, int facts = 4096, int work = 1_000_000) =>
        FiniteOntologyInference.Evaluate(Encoding.UTF8.GetBytes(Header + rows), facts, work);

    internal static void Run()
    {
        var empty = Evaluate(string.Empty);
        Check(empty.Status == FiniteOntologyStatus.Complete && empty.Work == 1 && empty.Facts.Count == 0,
            "empty fixed point");
        const string ground = "R|zero\nQ|seed|zero\n";
        var seeded = Evaluate(ground, facts: 1, work: 12);
        Check(seeded.Status == FiniteOntologyStatus.Complete && seeded.Work == 12 &&
            seeded.Facts.SequenceEqual(new[] { "F|zero" }), "zero-arity ground rule and exact work");
        for (int i = 0; i < 12; i++)
            Rejected(Evaluate(ground, work: i), FiniteOntologyStatus.Indeterminate);
        Rejected(Evaluate(ground, facts: 0), FiniteOntologyStatus.Indeterminate);
        Rejected(Evaluate(ground, work: -1), FiniteOntologyStatus.Invalid);
        Rejected(FiniteOntologyInference.Evaluate(new byte[65537]), FiniteOntologyStatus.Indeterminate);
        Rejected(Evaluate("C|" + new string('a', 1024) + "|Node\n"), FiniteOntologyStatus.Indeterminate);
        Rejected(Evaluate(string.Concat(Enumerable.Range(0, 513).Select(i => $"R|r{i:D3}\n"))),
            FiniteOntologyStatus.Indeterminate);
        foreach (string malformed in new[]
        {
            "\n", "R|x\r\n", "R|x", "R|é\n", "R|x\nR|x\n", "R|z\nR|a\n",
            "C|a|One\nC|a|Two\n", "R|x|One\nF|x|missing\n",
            "C|a|One\nR|x|Two\nF|x|a\n", "R|x|One\nQ|unsafe|x,?v\n",
            "R|x|One\nR|y|Two\nQ|bad|x,?v|y,?v\n",
            "R|x\nQ|same|x\nQ|same|x|x\n",
        })
            Rejected(Evaluate(malformed), FiniteOntologyStatus.Invalid);

        for (int graph = 0; graph < 512; graph++)
            CheckGraph(graph);
        Console.WriteLine("ATTO_FINITE_ONTOLOGY_NET_HOST_PASS graphs=512 cutoff_vectors=12");
    }

    private static void Rejected(FiniteOntologyResult result, FiniteOntologyStatus status) =>
        Check(result.Status == status && result.Facts.Count == 0 && result.Work == 0,
            $"expected atomic {status}, received {result.Status}");

    private static void CheckGraph(int mask)
    {
        var reachable = new bool[3, 3];
        var source = new StringBuilder("C|a|Node\nC|b|Node\nC|c|Node\nR|edge|Node|Node\nR|path|Node|Node\n");
        var expected = new List<string>();
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                if ((mask & 1 << (i * 3 + j)) != 0)
                {
                    reachable[i, j] = true;
                    string edge = $"F|edge|{(char)('a' + i)}|{(char)('a' + j)}";
                    source.Append(edge).Append('\n');
                    expected.Add(edge);
                }
        source.Append("Q|base|path,?x,?y|edge,?x,?y\nQ|step|path,?x,?z|path,?x,?y|edge,?y,?z\n");
        for (int k = 0; k < 3; k++)
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    reachable[i, j] |= reachable[i, k] && reachable[k, j];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                if (reachable[i, j]) expected.Add($"F|path|{(char)('a' + i)}|{(char)('a' + j)}");
        var actual = Evaluate(source.ToString());
        Check(actual.Status == FiniteOntologyStatus.Complete && actual.Facts.SequenceEqual(expected),
            $"reachable pairs for graph {mask}");
        Rejected(Evaluate(source.ToString(), work: actual.Work - 1), FiniteOntologyStatus.Indeterminate);
        Check(Evaluate(source.ToString(), work: actual.Work).Facts.SequenceEqual(expected),
            $"stable exact cutoff for graph {mask}");
    }
}
