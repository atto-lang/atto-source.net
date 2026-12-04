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

// Independent signed-integer state oracle: enumerate every length-four
// reserve/refund trace with charges 1..4, across limits 1..8.
int histories=0, comparisons=0, refused=0, accepted=0;
for(int limit=1;limit<=8;limit++)for(int trace=0;trace<4096;trace++){
    var ledger=new ActorArenaBudget(limit);
    long expected=0;int code=trace;
    for(int step=0;step<4;step++){
        int op=code%8;code/=8;
        int size=op%4+1;bool reserve=op<4;
        long next=expected+(reserve?size:-size);
        bool allowed=next>=0&&next<=limit, actual=true;
        try{if(reserve)ledger.Reserve(size);else ledger.Refund(size);}
        catch(InvalidOperationException){actual=false;}
        Check(actual==allowed);
        if(allowed){expected=next;accepted++;}else refused++;
        Check(ledger.ReservedBytes==expected);comparisons++;
    }
    histories++;
}
Check(histories==32768&&comparisons==131072&&accepted+refused==comparisons);
foreach(int invalid in new[]{0,-1,int.MinValue}){
    var ledger=new ActorArenaBudget(7);ledger.Reserve(4);
    try{ledger.Reserve(invalid);throw new Exception("invalid reserve");}catch(ArgumentOutOfRangeException){}
    try{ledger.Refund(invalid);throw new Exception("invalid refund");}catch(ArgumentOutOfRangeException){}
    Check(ledger.ReservedBytes==4);ledger.Refund(4);
}
Console.WriteLine($"NET_BUDGET_ORACLE_PASS histories={histories} comparisons={comparisons} accepted={accepted} denied={refused} invalid_controls=6");
