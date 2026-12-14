using Ores.Net.Runtime;
using B = Ores.Net.Runtime.ExecutionCreditBrokerV1;
using S = Ores.Net.Runtime.CreditStatus;
using L = Ores.Net.Runtime.CreditLane;

static void Need(bool ok) { if (!ok) throw new Exception("execution credit invariant"); }
static S Retry(Func<S> f)
{
    for (int n=0;n<100000;n++) { var s=f(); if(s!=S.Busy)return s; Thread.Yield(); }
    throw new Exception("contention did not settle");
}
L[] lanes=[L.Shared,L.Private,L.Untrusted,L.Control];
int cases=0;
for(int cap=1;cap<=4;cap++)for(int mask=0;mask<16;mask++)
{
    int used=0;for(int i=0;i<4;i++)used+=(mask>>i)&1;
    if(used>cap)continue;
    foreach(bool pending in new[]{false,true})for(int i=0;i<4;i++)
    {
        var b=new B(cap);
        for(int j=0;j<4;j++)if((mask&(1<<j))!=0)Need(b.TryAcquire(lanes[j]).Status==S.Ok);
        Need(b.SetControlPending(pending)==S.Ok);
        var got=b.TryAcquire(lanes[i]);
        bool allow=(mask&(1<<i))==0&&used<cap&&(!pending||i==3||used+1<cap);
        Need((got.Status==S.Ok)==allow&&(got.Lease is not null)==allow);
        Need(b.Snapshot()!.Value.Used==used+(allow?1:0));cases++;
    }
}
Need(cases==376);
var a=new B(1);var other=new B(1);
Need(a.TryAcquire((L)99).Status==S.Denied);
var old=a.TryAcquire(L.Shared).Lease!;var foreign=other.TryAcquire(L.Shared).Lease!;
Need(a.Cancel(foreign)==S.Denied&&a.Retire(foreign,true)==S.Denied);
Need(a.Cancel(old)==S.Ok&&a.Cancel(old)==S.Denied&&a.Retire(old,false)==S.Denied);
Need(a.Snapshot()!.Value.Used==1);Need(a.SetControlPending(true)==S.Ok);
Need(a.TryAcquire(L.Control).Status==S.Denied&&a.Retire(old,true)==S.Ok);
Need(a.Retire(old,true)==S.Denied&&a.TryAcquire(L.Private).Status==S.Denied);
var control=a.TryAcquire(L.Control).Lease!;Need(a.Retire(control,true)==S.Ok);
Need(a.SetControlPending(false)==S.Ok);
var current=a.TryAcquire(L.Shared).Lease!;Need(a.Retire(old,true)==S.Denied);
Need(a.Snapshot()!.Value.Used==1&&a.Retire(current,true)==S.Ok&&other.Retire(foreign,true)==S.Ok);
var limited=new B(1,2);
for(ulong i=1;i<=2;i++){var lease=limited.TryAcquire(L.Shared).Lease!;Need(lease.Epoch==i&&limited.Retire(lease,true)==S.Ok);}
Need(limited.TryAcquire(L.Shared).Status==S.Denied&&limited.Snapshot()!.Value.Used==0);
for(int round=0;round<128;round++)
{
    var b=new B(2);var lease=b.TryAcquire(L.Shared).Lease!;var peer=b.TryAcquire(L.Private).Lease!;
    using var start=new Barrier(3);var results=new S[3];
    var t1=new Thread(()=>{start.SignalAndWait();results[0]=Retry(()=>b.Retire(lease,true));});
    var t2=new Thread(()=>{start.SignalAndWait();results[1]=Retry(()=>b.Retire(lease,true));});
    var t3=new Thread(()=>{start.SignalAndWait();results[2]=Retry(()=>b.Cancel(lease));});
    t1.Start();t2.Start();t3.Start();t1.Join();t2.Join();t3.Join();
    Need((results[0]==S.Ok&&results[1]==S.Denied)||(results[1]==S.Ok&&results[0]==S.Denied));
    Need(results[2]==S.Ok||results[2]==S.Denied);Need(b.Snapshot()!.Value.Used==1);
    Need(b.Retire(lease,true)==S.Denied&&b.Retire(peer,true)==S.Ok&&b.Snapshot()!.Value.Used==0);
}
for(int cap=1;cap<=4;cap++)for(int round=0;round<32;round++)
{
    var b=new B(cap);using var start=new Barrier(4);
    var results=new B.Admission[4];var threads=new Thread[4];
    for(int i=0;i<4;i++){int index=i;threads[i]=new Thread(()=>{
        start.SignalAndWait();
        var status=Retry(()=>{var got=b.TryAcquire(lanes[index]);results[index]=got;return got.Status;});
        Need(status==S.Ok||status==S.Denied);
    });threads[i].Start();}
    foreach(var t in threads)t.Join();
    Need(results.Count(r=>r.Status==S.Ok)==cap&&b.Snapshot()!.Value.Used==cap);
    foreach(var got in results)if(got.Lease is not null)Need(b.Retire(got.Lease,true)==S.Ok);
    Need(b.Snapshot()!.Value.Used==0);
}
Console.WriteLine("NET_CREDIT_PASS cases=376 retirement_races=128 admission_races=128");
