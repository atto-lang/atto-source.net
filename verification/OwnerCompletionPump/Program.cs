using System;
using System.Threading;
using System.Threading.Tasks;
using Ores.Net.Runtime;

internal static class Program
{
    private static void Check(bool ok){if(!ok)throw new Exception("pump regression");}
    private static void Unexpected(ulong _) => throw new Exception("unexpected callback");
    private static void SnapshotWaitParity()
    {
        static void Inv(OwnerCompletionPump.ResourceSnapshot s) {
            Check(s.Free>=0&&s.Reserved>=0&&s.Ready>=0&&s.Running is 0 or 1&&s.Retired>=0);
            Check(s.Capacity==s.Free+s.Reserved+s.Ready+s.Running+s.Retired);
            Check(s.Drained==(s.Sealed&&s.Reserved+s.Ready+s.Running==0));
        }
        static void Expect(OwnerCompletionPump p,int f,int r,int q,int a,int x,bool seal,bool drain) {
            var s=p.Snapshot();Inv(s);
            Check(s.Free==f&&s.Reserved==r&&s.Ready==q&&s.Running==a&&s.Retired==x&&s.Sealed==seal&&s.Drained==drain);
        }
        var e=new OwnerCompletionPump(2,1);
        Expect(e,2,0,0,0,0,false,false);
        Check(e.TryReserve(out var first));Check(e.TryReserve(out var second));
        Expect(e,0,2,0,0,0,false,false);
        Check(e.Cancel(first));Expect(e,0,1,0,0,1,false,false);
        Check(e.Complete(second,7));Expect(e,0,0,1,0,1,false,false);
        e.Seal();Expect(e,0,0,1,0,1,true,false);
        Check(e.RunOne(int.MaxValue,v=>{Check(v==7);Expect(e,0,0,0,1,1,true,false);})==OwnerCompletionPump.Outcome.Ran);
        Expect(e,0,0,0,0,2,true,true);
        Check(e.RunOne(int.MaxValue,Unexpected)==OwnerCompletionPump.Outcome.Drained);
        for(int mode=0;mode<4;mode++)for(int round=0;round<128;round++){
            var p=new OwnerCompletionPump(1);Check(p.TryReserve(out var ticket));
            if(mode<2)p.Seal();
            using var gate=new Barrier(2);
            int m=mode;ulong value=(ulong)round;
            var producer=Task.Run(()=>{
                gate.SignalAndWait();
                if(m%2==0){Check(p.Complete(ticket,value));Check(!p.Complete(ticket,999));}
                else {Check(p.Cancel(ticket));Check(!p.Cancel(ticket));}
                if(m>=2)p.Seal();
            });
            gate.SignalAndWait();
            int calls=0;
            var outcome=p.RunOne(3000,v=>{calls++;Check(v==value);var s=p.Snapshot();Inv(s);Check(s.Running==1&&!s.Drained);});
            producer.GetAwaiter().GetResult();
            Check(m%2==0?outcome==OwnerCompletionPump.Outcome.Ran&&calls==1:outcome==OwnerCompletionPump.Outcome.Drained&&calls==0);
            Expect(p,1,0,0,0,0,true,true);
            Check(p.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Drained);
        }
        for(int round=0;round<32;round++){
            var p=new OwnerCompletionPump(8);Check(p.TryReserve(out var anchor));
            using var gate=new Barrier(3);
            void Sample(){
                gate.SignalAndWait();
                for(int i=0;i<1024;i++){
                    if(p.TryReserve(out var ticket))Check(p.Cancel(ticket));
                    Inv(p.Snapshot());
                }
            }
            var a=Task.Run(Sample);var b=Task.Run(Sample);gate.SignalAndWait();
            for(int i=0;i<1024;i++){if(i==512)p.Seal();var s=p.Snapshot();Inv(s);Check(s.Reserved>=1&&!s.Drained);}
            Task.WaitAll(a,b);Expect(p,7,1,0,0,0,true,false);
            Check(p.Complete(anchor,1));
            Check(p.RunOne(0,v=>{Check(v==1);Expect(p,7,0,0,1,0,true,false);})==OwnerCompletionPump.Outcome.Ran);
            Expect(p,8,0,0,0,0,true,true);
        }
        Console.WriteLine("NET_OWNER_SNAPSHOT_WAIT_PASS cases=512 samples=98304 guest=no");
    }
    private static void Main()
    {
        SnapshotWaitParity();
        var p=new OwnerCompletionPump(1,3);
        var other=new OwnerCompletionPump(1);
        Check(p.CanDispatchHere());
        Check(p.TryReserve(out var a));Check(!p.TryReserve(out _));
        // Matching live slot and generation on two separate pumps.
        Check(other.TryReserve(out var foreignTicket));
        Check(!other.Complete(a,1)&&!other.Cancel(a)&&!p.Complete(default,1));
        Check(!p.Complete(foreignTicket,1)&&!p.Cancel(foreignTicket));
        Check(other.Complete(foreignTicket,19));
        Check(other.RunOne(0,v=>Check(v==19))==OwnerCompletionPump.Outcome.Ran);
        Check(p.Cancel(a));Check(p.TryReserve(out var b));
        Check(!p.Complete(a,2)&&!p.Cancel(a));
        Check(p.Complete(b,42)&&!p.Complete(b,43)&&!p.Cancel(b));
        var foreign=Task.Run(()=>{Check(!p.CanDispatchHere());Check(p.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Foreign);});
        foreign.GetAwaiter().GetResult();
        Check(p.RunOne(0,v=>{
            Check(v==42&&!p.TryReserve(out _)&&!p.CanDispatchHere());
            Check(p.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Busy);
        })==OwnerCompletionPump.Outcome.Ran);
        Check(p.CanDispatchHere());Check(p.TryReserve(out var terminal));Check(p.Cancel(terminal));Check(!p.TryReserve(out _));p.Seal();Check(p.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Drained);
        // Use a separate pump for late completion and unwind controls.
        var q=new OwnerCompletionPump(1,1);
        Check(q.TryReserve(out var c));q.Seal();
        Check(!q.TryReserve(out _)&&q.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Timeout);
        Check(q.Complete(c,9));
        try{q.RunOne(0,v=>{Check(v==9);throw new InvalidOperationException("callback");});throw new Exception("missing exception");}
        catch(InvalidOperationException e){Check(e.Message=="callback");}
        Check(q.CanDispatchHere()&&q.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Drained);
        Check(!q.Complete(c,3));
        var exhausted=new OwnerCompletionPump(2,2);
        for(int pass=0;pass<2;pass++){
            Check(exhausted.TryReserve(out var x));Check(exhausted.TryReserve(out var y));
            Check(!exhausted.TryReserve(out _));Check(exhausted.Cancel(x));Check(exhausted.Complete(y,7));
            Check(exhausted.RunOne(0,v=>Check(v==7))==OwnerCompletionPump.Outcome.Ran);
        }
        Check(!exhausted.TryReserve(out _));exhausted.Seal();
        Check(exhausted.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Drained);
        for(int i=0;i<256;i++){
            var r=new OwnerCompletionPump(1);Check(r.TryReserve(out var ticket));
            var x=Task.Run(()=>r.Complete(ticket,11));var y=Task.Run(()=>r.Cancel(ticket));
            Task.WaitAll(x,y);Check(x.Result!=y.Result);r.Seal();
            var result=r.RunOne(0,v=>Check(v==11));
            Check(result==OwnerCompletionPump.Outcome.Ran||result==OwnerCompletionPump.Outcome.Drained);
            Check(r.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Drained);
        }
        var pump=new OwnerCompletionPump(8);var producers=new Task[4];
        for(int i=0;i<4;i++){
            int id=i;
            producers[i]=Task.Run(()=>{
                for(ulong n=1;n<=5000;n++){
                    OwnerCompletionPump.Ticket ticket;
                    while(!pump.TryReserve(out ticket)){Thread.Yield();}
                    Check(pump.Complete(ticket,((ulong)id<<32)|n));
                }
            });
        }
        var seen=new ulong[4];
        for(int n=0;n<20000;n++){
            Check(pump.RunOne(5000,v=>{
                int id=(int)(v>>32);Check(id>=0&&id<4);
                Check((v&0xffffffffUL)==++seen[id]);
            })==OwnerCompletionPump.Outcome.Ran);
        }
        Task.WaitAll(producers);foreach(ulong n in seen)Check(n==5000);
        pump.Seal();Check(pump.RunOne(0,Unexpected)==OwnerCompletionPump.Outcome.Drained);
        Check(!pump.TryReserve(out _));
        Console.WriteLine("NET_OWNER_PUMP_PASS records=20000 races=256 exhaustion=4");
    }
}
