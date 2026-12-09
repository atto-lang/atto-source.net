internal static class OwnerCompletionContended
{
    private const int Warm=1024, Count=10000;
    private static void Check(bool ok){if(!ok)throw new InvalidOperationException("contended invariant");}
    private static object? control;
    private static void Bench(int cap,int n){
        var p=new OwnerCompletionPump(cap);using var barrier=new Barrier(n+1);
        var stamps=new long[n*Count];var latency=new long[n*Count];var alloc=new long[n+1];var retries=new long[n];
        var seen=new int[n];var workers=new Thread[n];bool measured=false;int pos=0;
        long epoch=System.Diagnostics.Stopwatch.GetTimestamp();
        long Ticks()=>System.Diagnostics.Stopwatch.GetTimestamp()-epoch;
        double scale=1e9/System.Diagnostics.Stopwatch.Frequency;
        Action<ulong> callback=v=>{
            int id=(int)(v>>32),seq=(int)(uint)v;Check(id>=0&&id<n&&seen[id]++==seq);
            if(measured){Check(seq<Count);long dt=Ticks()-stamps[id*Count+seq];Check(dt>=0);latency[pos++]=(long)(dt*scale);}
        };
        for(int i=0;i<n;i++){
            int id=i;
            workers[i]=new Thread(()=>{
                for(int phase=0;phase<2;phase++){
                    bool m=phase==1;long rejected=0;
                    if(m)barrier.SignalAndWait();
                    long before=GC.GetAllocatedBytesForCurrentThread();
                    for(int seq=0;seq<(m?Count:Warm);seq++){
                        var t=p.Reserve();while(t is null){rejected++;Thread.Yield();t=p.Reserve();}
                        if(m)stamps[id*Count+seq]=Ticks();
                        Check(p.Complete(t,((ulong)id<<32)|(uint)seq));
                    }
                    long after=GC.GetAllocatedBytesForCurrentThread();
                    if(m){alloc[id]=after-before;retries[id]=rejected;}
                    barrier.SignalAndWait();
                }
            }){IsBackground=true};workers[i].Start();
        }
        for(int i=0;i<n*Warm;i++)Check(p.RunOne(10000,callback)==OwnerCompletionPump.Outcome.Ran);
        foreach(int x in seen)Check(x==Warm);Array.Clear(seen);measured=true;
        barrier.SignalAndWait();barrier.SignalAndWait();
        long before=GC.GetAllocatedBytesForCurrentThread(),start=Ticks();
        for(int i=0;i<n*Count;i++)Check(p.RunOne(10000,callback)==OwnerCompletionPump.Outcome.Ran);
        long elapsed=(long)((Ticks()-start)*scale),after=GC.GetAllocatedBytesForCurrentThread();
        alloc[n]=after-before;barrier.SignalAndWait();foreach(var w in workers)w.Join();
        foreach(int x in seen)Check(x==Count);Check(pos==n*Count&&elapsed>0);
        p.Seal();Check(p.RunOne(0,callback)==OwnerCompletionPump.Outcome.Drained);
        Array.Sort(latency);long total=0,rejectedTotal=0;foreach(long x in alloc)total+=x;foreach(long x in retries)rejectedTotal+=x;
        long Percentile(int q)=>latency[(latency.Length*q+99)/100-1];
        Console.WriteLine(FormattableString.Invariant($"DOTNET_OWNER_CONTENDED producers={n} capacity={cap} completions={n*Count} elapsed_ns={elapsed} retry_attempts={rejectedTotal} p50_ns={Percentile(50)} p95_ns={Percentile(95)} p99_ns={Percentile(99)} allocated_bytes={total}"));
    }
    public static void Run(){
        long before=GC.GetAllocatedBytesForCurrentThread();System.Threading.Volatile.Write(ref control,new byte[4096]);
        Check(GC.GetAllocatedBytesForCurrentThread()>before);
        foreach(int cap in new[]{8,64})foreach(int n in new[]{1,2,4,8,16})Bench(cap,n);
        Console.WriteLine("DOTNET_OWNER_CONTENDED_PASS cases=10 completions=620000");
    }
}
