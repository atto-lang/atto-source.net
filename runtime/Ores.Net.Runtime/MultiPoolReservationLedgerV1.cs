namespace Ores.Net.Runtime;

// Trusted host accounting primitive, not guest authority or physical-free evidence.
// Callers keep request/output spans stable while a call is in progress.
public sealed class MultiPoolReservationLedgerV1 {
    public sealed class Receipt { internal Receipt() {} }
    private readonly object gate = new();
    private readonly ulong[] caps, used, scratch, generations, charges;
    private readonly Receipt?[] receipts;
    public MultiPoolReservationLedgerV1(ReadOnlySpan<ulong> capacities, int slots) {
        if (capacities.Length < 1 || capacities.Length > 64 ||
            slots < 1 || slots > 65536 || (long)slots * capacities.Length > 1048576)
            throw new ArgumentOutOfRangeException(nameof(slots), "ledger dimensions");
        caps = capacities.ToArray();
        used = new ulong[caps.Length]; scratch = new ulong[caps.Length];
        receipts = new Receipt?[slots]; generations = new ulong[slots];
        charges = new ulong[slots * caps.Length]; Array.Fill(generations, 1UL);
    }
    public Receipt? Reserve(ReadOnlySpan<ulong?> request) {
        lock (gate) {
            if (request.Length != caps.Length) return null;
            bool any = false;
            for (int p=0; p<caps.Length; p++) {
                ulong? item = request[p]; any |= item.HasValue;
                ulong charge = item.GetValueOrDefault(); scratch[p] = charge;
                if (charge > caps[p] - used[p]) return null;
            }
            if (!any) return null;
            for (int s=0; s<receipts.Length; s++) {
                if (receipts[s] is not null || generations[s] == ulong.MaxValue) continue;
                // Allocate before committing any debit.
                var receipt = new Receipt();
                for (int p=0; p<caps.Length; p++) {
                    charges[s*caps.Length+p] = scratch[p]; used[p] += scratch[p];
                }
                receipts[s] = receipt; return receipt;
            }
            return null;
        }
    }
    public bool AcknowledgeReclaim(Receipt? receipt) {
        if (receipt is null) return false;
        lock (gate) {
            for (int s=0; s<receipts.Length; s++) {
                if (!ReferenceEquals(receipts[s], receipt)) continue;
                for (int p=0; p<caps.Length; p++) {
                    int i=s*caps.Length+p; used[p] -= charges[i]; charges[i]=0;
                }
                receipts[s]=null; generations[s]++; return true;
            }
            return false;
        }
    }
    public bool SnapshotInto(Span<ulong> output) {
        lock (gate) {
            if (output.Length != used.Length) return false;
            used.AsSpan().CopyTo(output); return true;
        }
    }
}
