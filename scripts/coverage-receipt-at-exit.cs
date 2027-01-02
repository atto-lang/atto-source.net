using System.Globalization;
using Ores.Net.Runtime;

/// <summary>
/// compile-shared-program.sh adds this to programs from <c>oresnet emit-coverage-nominal-csharp-v1</c>, which end in more ways than
/// returning from main: writes the receipt to the new file <c>ATTO_COVERAGE_RECEIPT</c> when the
/// process ends, also after <c>process.exit</c>. <c>ATTO_COVERAGE_SITES</c> is the number of sites
/// in the map. A process that is killed writes none.
/// </summary>
internal static class CoverageReceiptAtExit
{
    internal static void Enable()
    {
        string? path = Environment.GetEnvironmentVariable("ATTO_COVERAGE_RECEIPT");
        if (string.IsNullOrEmpty(path) || Path.Exists(path) ||
            !int.TryParse(Environment.GetEnvironmentVariable("ATTO_COVERAGE_SITES"), NumberStyles.None,
                CultureInfo.InvariantCulture, out int sites) || sites is < 1 or > CoverageCountersV1.MaxSites)
        {
            Console.Error.WriteLine("atto-coverage: set ATTO_COVERAGE_RECEIPT to a new file and ATTO_COVERAGE_SITES to the map's site count");
            Environment.Exit(125);
            return;
        }
        int written = 0;
        void Write(long status)
        {
            if (Interlocked.Exchange(ref written, 1) != 0) return;
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(CoverageCountersV1.Receipt(sites, status, status));
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write(Environment.ExitCode);
        // The status of a process that aborts.
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Write(134);
    }
}
