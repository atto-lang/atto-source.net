using System.Globalization;
using Ores.Net.Runtime;

/// <summary>
/// compile-shared-program.sh adds this to programs from <c>oresnet emit-profile-nominal-csharp-v1</c>: writes the call counts to the
/// new file <c>ATTO_CALL_COUNTS</c> when the process ends, also after <c>process.exit</c>.
/// <c>ATTO_CALL_FUNCTIONS</c> is the number of functions in the map. A process that is killed writes
/// none, and a call that has not ended by then has entered and neither returned nor failed.
/// </summary>
internal static class CallCountsAtExit
{
    internal static void Enable()
    {
        string? path = Environment.GetEnvironmentVariable("ATTO_CALL_COUNTS");
        if (string.IsNullOrEmpty(path) || Path.Exists(path) ||
            !int.TryParse(Environment.GetEnvironmentVariable("ATTO_CALL_FUNCTIONS"), NumberStyles.None,
                CultureInfo.InvariantCulture, out int functions) || functions is < 1 or > CallCountersV1.MaxFunctions)
        {
            Console.Error.WriteLine("atto-profiler: set ATTO_CALL_COUNTS to a new file and ATTO_CALL_FUNCTIONS to the map's function count");
            Environment.Exit(125);
            return;
        }
        int written = 0;
        void Write()
        {
            if (Interlocked.Exchange(ref written, 1) != 0) return;
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(CallCountersV1.Snapshot(functions, 1));
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write();
        // A process that aborts.
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Write();
    }
}
