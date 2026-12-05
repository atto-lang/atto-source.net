namespace Ores.Net.Runtime;

// Trusted host accounting only. Reclaim acknowledgement requires actual free.
public sealed class PhysicalReservationLedgerV1 {
 public sealed class Receipt { internal Receipt() {} }
 private readonly object gate=new();
 private readonly ulong cap;
 private readonly Receipt?[] receipts;
 private readonly ulong[] charges,generations,tickets;
 // Monotonic unsigned ticket IDs; zero and UInt64.MaxValue are reserved.
 private ulong nextTicket=1;
 private ulong used;
 public PhysicalReservationLedgerV1(ulong cap,int capacity){
  if(capacity<1||capacity>65536)throw new ArgumentOutOfRangeException(nameof(capacity));
  this.cap=cap;receipts=new Receipt?[capacity];charges=new ulong[capacity];generations=new ulong[capacity];tickets=new ulong[capacity];
  Array.Fill(generations,1UL);
 }
#if ATTO_LEDGER_FINAL_GENERATION_TEST
 // Test-only seeding before publication. Not compiled into production.
 internal void SeedFinalGenerationForTest(){
  lock(gate){
   if(used!=0||receipts.Any(r=>r is not null))throw new InvalidOperationException("nonempty test ledger");
   Array.Fill(generations,ulong.MaxValue-1);
  }
 }
#endif
 public ulong Used {get {lock(gate)return used;}}
 public Receipt? Reserve(ulong bytes){
  if(bytes==0)throw new ArgumentOutOfRangeException(nameof(bytes));
  lock(gate){
   if(bytes>cap-used)return null;
   for(int i=0;i<receipts.Length;i++)if(receipts[i] is null&&tickets[i]==0&&generations[i]!=ulong.MaxValue){
    var r=new Receipt();receipts[i]=r;charges[i]=bytes;used+=bytes;return r;
   }
   return null;
  }
 }
 // Allocation-free primitive receipt path. Zero means denied or exhausted.
 public ulong ReserveToken(ulong bytes){
  if(bytes==0)throw new ArgumentOutOfRangeException(nameof(bytes));
  lock(gate){
   if(nextTicket==ulong.MaxValue||bytes>cap-used)return 0;
   for(int i=0;i<receipts.Length;i++)if(receipts[i] is null&&tickets[i]==0&&generations[i]!=ulong.MaxValue){
    ulong ticket=nextTicket++;
    charges[i]=bytes;tickets[i]=ticket;used+=bytes;
    return ticket;
   }
   return 0;
  }
 }
 // Ledger-local, single-use, monotonic token; cannot be replayed after reclaim.
 public bool AcknowledgeReclaimToken(ulong ticket){
  if(ticket==0||ticket==ulong.MaxValue)return false;
  lock(gate){
   for(int i=0;i<tickets.Length;i++)if(tickets[i]==ticket){
    used-=charges[i];charges[i]=0;tickets[i]=0;generations[i]++;
    return true;
   }
   return false;
  }
 }
 public bool AcknowledgeReclaim(Receipt? receipt){
  if(receipt is null)return false;
  lock(gate){
   for(int i=0;i<receipts.Length;i++)if(ReferenceEquals(receipts[i],receipt)){
    used-=charges[i];charges[i]=0;receipts[i]=null;generations[i]++;return true;
   }
   return false;
  }
 }
}
