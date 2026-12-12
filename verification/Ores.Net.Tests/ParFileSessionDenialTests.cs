using Ores.Net.Compiler;

// Source denial only: no claim about validating a protocol's graph or executing guests.
internal static class ParFileSessionDenialTests
{
    internal static void Run()
    {
        foreach (string name in new[] {
            "file-session-static-valid", "file-session-legacy-equivalent",
            "file-session-header-mismatch", "file-session-terminal-outgoing",
            "file-session-foreign-target"
        })
        {
            string source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
                "actor-protocol-typestate-v1", name + ".atto"));
            RejectBoth(source, source.IndexOf("protocol", StringComparison.Ordinal));
        }
        foreach (string source in new[] {
            "define /* gap */ protocol P as end",
            "define pub protocol P as end"
        })
            RejectBoth(source, source.IndexOf("protocol", StringComparison.Ordinal));

        const string scalar = "fnc main():int{ /* define protocol P as end */ return 42; }";
        _ = OresParser.Parse(scalar);
        _ = OresStructuredParser.Parse(scalar);
        Console.WriteLine("PAR_FILESESSION_DENIAL_PASS: five shared fixtures, two contextual declarations, two scalar controls; no protocol guest");
    }

    private static void RejectBoth(string source, int offset)
    {
        if (offset < 0) throw new Exception("Missing protocol keyword");
        foreach (Action parse in new Action[] {
            () => { _ = OresParser.Parse(source); },
            () => { _ = OresStructuredParser.Parse(source); }
        })
        {
            try { parse(); }
            catch (FormatException ex) when (
                ex.Message.StartsWith("E_PROTOCOL_RUNTIME_UNSUPPORTED:", StringComparison.Ordinal) &&
                ex.Message.EndsWith("offset " + offset, StringComparison.Ordinal))
            { continue; }
            throw new Exception("Expected explicit protocol denial at offset " + offset);
        }
    }
}
