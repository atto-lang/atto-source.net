using System.Buffers.Binary;

namespace Ores.Net.Runtime;

/// <summary>
/// Call counts of a guest compiled with <c>oresnet emit-profile-nominal-csharp-v1</c>: for each
/// function how many calls entered it, returned, and ended in an error. Nothing is timed. Ordinary
/// guests never refer to this class, so trimming removes it from their executables.
/// </summary>
public static class CallCountersV1
{
    /// <summary>The limit of one snapshot.</summary>
    public const int MaxFunctions = 512;
    // One more than fits in 32 bits means "more than can be counted", and stays.
    private const long Saturated = 1L << 32;
    private static readonly long[] Counters = new long[3 * MaxFunctions];

    private static void Add(int counter)
    {
        ref long value = ref Counters[counter];
        if (Volatile.Read(ref value) < Saturated) Interlocked.Increment(ref value);
    }

    // None of these allocates.
    public static void Entered(int function) => Add(3 * function);
    public static void Returned(int function) => Add(3 * function + 1);
    public static void Failed(int function) => Add(3 * function + 2);

    // The ends are read first: a call that starts and ends in between must not look like an end without a start.
    public static (long Entered, long Returned, long Failed) Read(int function)
    {
        long failed = Get(3 * function + 2), returned = Get(3 * function + 1);
        return (Get(3 * function), returned, failed);
    }

    private static long Get(int counter) => Math.Min(Volatile.Read(ref Counters[counter]), Saturated);

    /// <summary>
    /// The frame that atto-profiler reads (docs/CALL_COUNTS_V1.md there): "ATTOCC01", the number of
    /// rows, 0, the ordinal of the snapshot, then for each function its number from 1, the three counts and
    /// whether one of them is too large to count. Little-endian.
    /// </summary>
    public static byte[] Snapshot(int count, long ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxFunctions);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        var frame = new byte[24 + 20 * count];
        "ATTOCC01"u8.CopyTo(frame);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), count);
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(16), ordinal);
        for (int at = 0; at < count; at++)
        {
            Span<byte> row = frame.AsSpan(24 + 20 * at, 20);
            var (entered, returned, failed) = Read(at);
            BinaryPrimitives.WriteInt32LittleEndian(row, at + 1);
            BinaryPrimitives.WriteUInt32LittleEndian(row[4..], (uint)Math.Min(entered, uint.MaxValue));
            BinaryPrimitives.WriteUInt32LittleEndian(row[8..], (uint)Math.Min(returned, uint.MaxValue));
            BinaryPrimitives.WriteUInt32LittleEndian(row[12..], (uint)Math.Min(failed, uint.MaxValue));
            row[16] = entered == Saturated || returned == Saturated || failed == Saturated ? (byte)1 : (byte)0;
        }
        return frame;
    }
}
