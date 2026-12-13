using R=Ores.Net.Runtime.PoolRetirementRegistryV1;
internal static class Program {
    static void Need(bool ok){if(!ok)throw new Exception("physical arbitration");}
    static void Main(){
        for(int round=0;round<256;round++){
            var r=new R(1,8,2,8,2);
            var old=r.EnrollPhysical()!;Need(old is not null&&r.SettlePhysical(old));
            var t=r.EnrollPhysical()!;var peer=r.EnrollPhysical()!;Need(t is not null&&peer is not null);
            r.Close();using var gate=new ManualResetEventSlim();
            var c=Task.Run(()=>{Need(gate.Wait(TimeSpan.FromSeconds(5)));return r.CancelPhysical(t!);});
            var s=Task.Run(()=>{Need(gate.Wait(TimeSpan.FromSeconds(5)));return r.SettlePhysical(t!);});
            var q=Task.Run(()=>{Need(gate.Wait(TimeSpan.FromSeconds(5)));return r.QuarantinePhysical(t!);});
            gate.Set();Need(Task.WaitAll(new Task[]{c,s,q},TimeSpan.FromSeconds(5)));
            bool settled=s.Result,quarantined=q.Result;
            Need(settled!=quarantined&&!r.SettlePhysical(old!)&&!r.TryRetire());
            var snap=r.Observe();Need(snap.PhysicalLive==1&&snap.PhysicalCancelled==0&&snap.PhysicalQuarantine==(quarantined?1:0)&&snap.PhysicalFailed==quarantined);
            Need(!r.CancelPhysical(t!)&&!r.SettlePhysical(t!)&&!r.QuarantinePhysical(t!));
            Need(r.SettlePhysical(peer!)==settled&&r.TryRetire()==settled);
        }
        Console.WriteLine("PHYSICAL_RACE_PRODUCT_PASS races=256 stale=256 peer=256");
    }
}
