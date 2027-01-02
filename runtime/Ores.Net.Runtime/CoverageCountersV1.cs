using System.Buffers.Binary;

namespace Ores.Net.Runtime;

/// <summary>
/// Counters of a guest compiled with <c>oresnet compile-coverage-v1</c> or
/// <c>emit-coverage-nominal-csharp-v1</c>. Ordinary guests never
/// refer to this class, so trimming removes it from their executables.
/// </summary>
public static class CoverageCountersV1
{
    public const int MaxSites = 65_536;
    private static readonly long[] Counters = new long[MaxSites];

    /// <summary>Counts one hit. Stops at 4,294,967,295; never allocates.</summary>
    public static void Hit(int site)
    {
        ref long counter = ref Counters[site];
        if (Volatile.Read(ref counter) < uint.MaxValue) Interlocked.Increment(ref counter);
    }

    /// <summary>Counts one hit in a condition, which stays true.</summary>
    public static bool Count(int site)
    {
        Hit(site);
        return true;
    }

    /// <summary>Counts the missing else of a branch: a hit when its condition is false.</summary>
    public static void HitUnless(bool condition, int site)
    {
        if (!condition) Hit(site);
    }

    /// <summary>
    /// Writes the receipt to the new file <c>ATTO_COVERAGE_RECEIPT</c> when the process ends, also
    /// after <c>process.exit</c>. <c>ATTO_COVERAGE_SITES</c> is the number of sites in the map.
    /// A process that is killed writes none.
    /// </summary>
    public static void WriteReceiptAtExit()
    {
        string? path = Environment.GetEnvironmentVariable("ATTO_COVERAGE_RECEIPT");
        if (string.IsNullOrEmpty(path) || Path.Exists(path) ||
            !int.TryParse(Environment.GetEnvironmentVariable("ATTO_COVERAGE_SITES"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int sites) || sites is < 1 or > MaxSites)
            throw new ArgumentException("atto-coverage: set ATTO_COVERAGE_RECEIPT to a new file and ATTO_COVERAGE_SITES to the map's site count");
        int written = 0;
        void Write(long status)
        {
            if (Interlocked.Exchange(ref written, 1) != 0) return;
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(Receipt(sites, status, status));
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write(Environment.ExitCode);
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Write(134);
    }

    public static long Read(int site) => Math.Min(Volatile.Read(ref Counters[site]), uint.MaxValue);

    /// <summary>
    /// The receipt that atto-coverage reads: "ATTOCOV1", signal, entry status, entry result,
    /// count, then the counters, all little-endian 64-bit.
    /// </summary>
    public static byte[] Receipt(int count, long status, long result)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxSites);
        var receipt = new byte[40 + 8 * count];
        "ATTOCOV1"u8.CopyTo(receipt);
        void Put(int slot, long value) => BinaryPrimitives.WriteInt64LittleEndian(receipt.AsSpan(8 * slot), value);
        Put(1, 0);
        Put(2, status);
        Put(3, result);
        Put(4, count);
        for (int i = 0; i < count; i++) Put(5 + i, Read(i));
        return receipt;
    }
}
