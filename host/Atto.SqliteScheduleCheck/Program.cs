using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

[StructLayout(LayoutKind.Sequential)]
internal struct Policy {
    internal ulong Interval, Threshold, RetryBase, RetryCap;
    internal int MaxPages;
    internal ulong MaxBytes;
}
[StructLayout(LayoutKind.Sequential)]
internal struct Mutation {
    internal int Status;
    internal long Version, Sequence;
}
[StructLayout(LayoutKind.Sequential)]
internal struct Progress {
    internal ulong Committed, Durable, Now, RetryAt;
    internal int Uncertain;
}
internal sealed class Driver : SafeHandleZeroOrMinusOneIsInvalid {
    internal Driver(nint p):base(true){SetHandle(p);}
    protected override bool ReleaseHandle(){Native.Close(handle);return true;}
}
internal static partial class Native {
    private const string Lib="atto_sqlite_schedule";
    [LibraryImport(Lib,EntryPoint="atto_snapshot_driver_open",StringMarshalling=StringMarshalling.Utf8)]
    internal static partial int Open(string path,Policy p,ulong now,out nint handle);
    [LibraryImport(Lib,EntryPoint="atto_snapshot_driver_put",StringMarshalling=StringMarshalling.Utf8)]
    internal static unsafe partial Mutation Put(Driver d,ulong now,string id,byte* digest,string key,long expected,byte* bytes,nuint size);
    [LibraryImport(Lib,EntryPoint="atto_snapshot_driver_tick")]
    internal static partial int Tick(Driver d,ulong now,int force,int pages);
    [LibraryImport(Lib,EntryPoint="atto_snapshot_driver_progress")]
    internal static partial int GetProgress(Driver d,out Progress p);
    [LibraryImport(Lib,EntryPoint="atto_snapshot_driver_close")]
    internal static partial void Close(nint d);
}
internal static class Program {
    private static void Check(bool ok){if(!ok)throw new InvalidOperationException("scheduled snapshot ABI mismatch");}
    private static Driver Open(string path){
        Policy p=new(){Interval=10,Threshold=2,RetryBase=3,RetryCap=8,MaxPages=128,MaxBytes=128*4096};
        Check(Native.Open(path,p,0,out nint d)==0&&d!=0);return new Driver(d);
    }
    private static unsafe int Put(Driver d,ulong now,string id){
        byte* digest=stackalloc byte[32];new Span<byte>(digest,32).Clear();
        byte b=1;return Native.Put(d,now,id,digest,id,0,&b,1).Status;
    }
    private static void State(Driver d,ulong c,ulong durable){
        Check(Native.GetProgress(d,out Progress p)==0&&p.Committed==c&&p.Durable==durable&&p.Uncertain==0);
    }
    private static void Main(){
        string dir=Path.Combine(Path.GetTempPath(),"atto-net-schedule-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        string path=Path.Combine(dir,"db");
        try{
            using(Driver d=Open(path)){
                Check(Put(d,1,"a")==0);Check(Put(d,2,"a")==1);State(d,1,0);
                Check(Native.Tick(d,10,0,128)==1);Check(Native.Tick(d,11,0,1)==4);
                Check(Native.Tick(d,12,1,128)==2);Check(Native.Tick(d,14,0,128)==3);State(d,1,1);
                Check(Put(d,15,"b")==0);
            }
            using(Driver d=Open(path)){
                Check(Put(d,1,"a")==1);Check(Put(d,2,"b")==0);State(d,1,0);
                Check(Native.Tick(d,2,1,128)==3);State(d,1,1);
            }
            Console.WriteLine("scheduled SQLite C ABI: .NET host witness passed");
        }finally{Directory.Delete(dir,true);}
    }
}
