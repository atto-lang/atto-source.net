using Ores.Net.Runtime;
using H=Ores.Net.Runtime.ActorSlabTemporalHeap;
static void Check(bool b){if(!b)throw new Exception("assert");}
static void Deny(Action f){try{f();throw new Exception("accepted");}catch(InvalidOperationException){}}
static H Heap()=>new(new ActorSlabHeapConfig(65536,65536){CommitGranule=4096,HandleCapacity=2,HandleGenerationBits=2},2,2);
using(var a=Heap())using(var b=Heap()){
    var x=a.Allocate(1);var y=b.Allocate(1);Check(x.Word==y.Word);Deny(()=>a.Acquire(y,H.Mode.Read));
    using(var w=a.Acquire(x,H.Mode.Write)){
        w.Write(new byte[]{42});Deny(()=>w.Write(new byte[2]));Deny(()=>a.Acquire(x,H.Mode.Read));
        a.Allocate(8192);var data=new byte[1];w.Read(data);Check(data[0]==42);
    }
    using(var r=a.Acquire(x,H.Mode.Read)){a.Destroy(x);Deny(()=>a.Acquire(x,H.Mode.Read));var data=new byte[1];r.Read(data);Check(data[0]==42);}
    var n=a.Allocate(1);Deny(()=>a.Acquire(x,H.Mode.Read));
    var lease=a.Acquire(n,H.Mode.Read);a.Dispose();var output=new byte[1];lease.Read(output);Check(output[0]==0);
    lease.Dispose();lease.Dispose();Deny(()=>lease.Read(output));Check(a.Counts()==((nuint)0,0));
}
for(int i=0;i<100;i++){
    using var h=Heap();var x=h.Allocate(1);h.Allocate(1);
    using(var w=h.Acquire(x,H.Mode.Write))w.Write(new byte[]{9});
    using var pinned=new CountdownEvent(2);using var stopped=new ManualResetEventSlim();using var first=new ManualResetEventSlim();using var last=new ManualResetEventSlim();
    var a=Task.Run(()=>{try{using var r=h.Acquire(x,H.Mode.Read);pinned.Signal();stopped.Wait();var data=new byte[1];r.Read(data);Check(data[0]==9);}finally{first.Set();}});
    var b=Task.Run(()=>{using var r=h.Acquire(x,H.Mode.Read);pinned.Signal();stopped.Wait();var data=new byte[1];r.Read(data);Check(data[0]==9);last.Wait();});
    if(!pinned.Wait(TimeSpan.FromSeconds(10)))throw new Exception("pin timeout");
    try{Deny(()=>h.Acquire(x,H.Mode.Write));h.Dispose();Check(h.Counts()==((nuint)1,2));stopped.Set();if(!first.Wait(TimeSpan.FromSeconds(10)))throw new Exception("release timeout");Check(h.Counts()==((nuint)1,1));}
    finally{stopped.Set();last.Set();Task.WaitAll(a,b);}
    Check(h.Counts()==((nuint)0,0));
}
Console.WriteLine("NET_TEMPORAL_PASS dual_reader_stop=100");
