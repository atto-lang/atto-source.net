using System;
using System.Threading;
using Ores.Net.Runtime;
static class Program {
 static void Need(bool b){if(!b)throw new Exception("backing");}
 static void Debt(MultiPoolReservationLedgerV1 l,ulong a,ulong b){Span<ulong> x=stackalloc ulong[2];Need(l.SnapshotInto(x)&&x[0]==a&&x[1]==b);}
 static void Main(){
  var l=new MultiPoolReservationLedgerV1(new ulong[]{248,1},2);
  Need(l.TryReserveValue(new ulong?[]{null,1},out var peer));
  int cases=0,accepted=0,denied=0;
  for(int budget=8;budget<=248;budget++)for(int repeat=0;repeat<2;repeat++){
   using(var a=GrowingArrayBackingV1.TryOpen(l,budget)??throw new Exception("allocation")){
    Debt(l,248,1);Need(GrowingArrayBackingV1.TryOpen(l,budget) is null);
    int n=budget>=248?16:budget>=120?8:budget>=56?4:budget>=24?2:1;
    for(int k=0;k<n;k++){Need(a.Add(long.MinValue+k));accepted++;Need(a.Size()==k+1);}
    Need(!a.Add(77));denied++;
    for(int k=0;k<n;k++)Need(a.Get(k)==long.MinValue+k);
    a.Set(n-1,long.MaxValue);Need(a.Get(n-1)==long.MaxValue);
    Need(!a.ValidIndex(-1)&&!a.ValidIndex(4294967296L)&&!a.ValidIndex(n));
    int caught=0;var t=new Thread(()=>{try{a.Add(1);}catch(InvalidOperationException){caught++;}try{a.Dispose();}catch(InvalidOperationException){caught++;}});
    t.Start();t.Join();Need(caught==2&&a.Size()==n);Debt(l,248,1);
   }Debt(l,0,1);cases++;
  }
  Need(GrowingArrayBackingV1.TryOpen(l,7) is null&&GrowingArrayBackingV1.TryOpen(l,249) is null);
  var x=GrowingArrayBackingV1.TryOpen(l,8)??throw new Exception();x.Dispose();x.Dispose();
  try{x.Get(0);throw new Exception("access");}catch(InvalidOperationException){}
  Need(l.AcknowledgeReclaimValue(peer));Debt(l,0,0);
  Need(cases==482&&denied==482&&accepted==2752);
  Console.WriteLine($"MANAGED_ARRAY_BACKING_PASS cases={cases} adds={accepted} denials={denied} foreign=964");
 }
}
