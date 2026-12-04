using Ores.Net.Runtime;
static void Check(bool ok){if(!ok)throw new Exception("boundary oracle");}
ulong h=1UL<<63,m=ulong.MaxValue;
ulong[] v={0,1,2,h-1,h,h+1,m-1,m};
int cases=0,admit=0,deny=0;
foreach(ulong cap in v)for(int a=1;a<v.Length;a++)for(int b=1;b<v.Length;b++)for(int order=0;order<2;order++){
 var l=new PhysicalReservationLedgerV1(cap,2);
 var receipts=new PhysicalReservationLedgerV1.Receipt?[2];
 ulong[] sizes={v[a],v[b]};UInt128 used=0;
 for(int i=0;i<2;i++){
  bool expected=used+sizes[i]<=cap;var r=l.Reserve(sizes[i]);Check((r!=null)==expected);
  if(r!=null){receipts[i]=r;used+=sizes[i];admit++;}else deny++;
  Check((UInt128)l.Used==used);
 }
 foreach(int i in new[]{order,1-order})if(receipts[i]!=null){
  Check(l.AcknowledgeReclaim(receipts[i]));used-=sizes[i];
  Check(!l.AcknowledgeReclaim(receipts[i]));Check((UInt128)l.Used==used);
 }
 Check(l.Used==0);cases++;
}
Check(cases==784&&admit==622&&deny==946);
Console.WriteLine("LEDGER_U64_PASS cases=784 admits=622 denies=946");
