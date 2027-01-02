namespace Ores.Net.Compiler;

/// <summary>
/// <c>--pthreads=N</c>: how many threads the compiler itself may use, 1 to 256,
/// with 4 as the default. The output is the same for every N. This compiler does
/// all its work on one thread, so it is within every limit. It still refuses a bad
/// count, so a command line means the same for every Atto compiler.
/// </summary>
internal static class PthreadsOption
{
    internal const int Default = 4;
    internal const int Max = 256;
    private const string Name = "--pthreads";

    /// <summary>The limit and the other arguments. An option after <c>--</c> is not ours.</summary>
    internal static (int Threads, string[] Others) Take(string[] args)
    {
        int threads = Default;
        bool seen = false, open = true;
        var rest = new List<string>();
        foreach (string arg in args)
        {
            if (arg == "--") open = false;
            if (!open || (arg != Name && !arg.StartsWith(Name + "=", StringComparison.Ordinal)))
            {
                rest.Add(arg);
                continue;
            }
            if (seen) throw new FormatException("E_PTHREADS: --pthreads was given more than once");
            seen = true;
            // Plain decimal digits only: no sign, space or leading zero.
            string text = arg.Length > Name.Length ? arg[(Name.Length + 1)..] : "";
            threads = text.Length is > 0 and <= 3 && text[0] != '0' && text.All(char.IsAsciiDigit)
                ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : 0;
            if (threads is < 1 or > Max)
                throw new FormatException($"E_PTHREADS: expected --pthreads=N with N from 1 to {Max}");
        }
        return (threads, rest.ToArray());
    }
}
