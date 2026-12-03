using Ores.Net.Runtime;
using System.Threading;
static void Check(bool x){if(!x)throw new Exception("budget invariant");}
var cap = new ActorArenaBudget(long.MaxValue);
cap.Reserve(int.MaxValue);cap.Refund(int.MaxValue);Check(cap.ReservedBytes==0);
int denied=0;
for(int round=0;round<64;round++){
    var ledger=new ActorArenaBudget(7);
    using var start=new Barrier(3);using var held=new Barrier(3);
    bool[] admitted=new bool[2];Exception?[] errors=new Exception?[2];
    var threads=Enumerable.Range(0,2).Select(i=>new Thread(()=>{
        try{
            start.SignalAndWait();
            try{ledger.Reserve(4);admitted[i]=true;}
            catch(InvalidOperationException){ }
            held.SignalAndWait();
            if(admitted[i])ledger.Refund(4);
        }catch(Exception e){errors[i]=e;}
    })).ToArray();
    foreach(var t in threads)t.Start();
    start.SignalAndWait();held.SignalAndWait();
    foreach(var t in threads)t.Join();
    Check(errors.All(e=>e is null));Check(admitted.Count(x=>x)==1);
    Check(ledger.ReservedBytes==0);denied++;
    try{ledger.Refund(1);throw new Exception("invalid refund accepted");}catch(InvalidOperationException){}
    Check(ledger.ReservedBytes==0);
    ledger.Reserve(7);Check(ledger.ReservedBytes==7);ledger.Refund(7);
}
Console.WriteLine($"NET_BUDGET_CONTENTION_PASS rounds=64 denied={denied} underflow_checks=64");
