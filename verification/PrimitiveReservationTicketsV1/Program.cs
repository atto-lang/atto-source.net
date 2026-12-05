using Ores.Net.Runtime;
static void Check(bool x){if(!x)throw new Exception("primitive ticket invariant");}
var a=new PhysicalReservationLedgerV1(12,2);var b=new PhysicalReservationLedgerV1(12,2);
ulong x=a.ReserveToken(4),y=a.ReserveToken(8);Check(x!=0&&y!=0&&x!=y&&a.Used==12);
Check(!b.AcknowledgeReclaimToken(x)&&b.Used==0);
Check(a.AcknowledgeReclaimToken(x)&&a.Used==8);
Check(!a.AcknowledgeReclaimToken(x)&&a.Used==8);
ulong z=a.ReserveToken(4);Check(z!=0&&z!=x&&z!=y&&a.Used==12);
Check(a.AcknowledgeReclaimToken(y)&&a.AcknowledgeReclaimToken(z)&&a.Used==0);
Check(!a.AcknowledgeReclaimToken(y)&&!a.AcknowledgeReclaimToken(0)&&!a.AcknowledgeReclaimToken(ulong.MaxValue));
var many=new PhysicalReservationLedgerV1(4096,4096);var tickets=new ulong[4096];
for(int i=0;i<tickets.Length;i++){tickets[i]=many.ReserveToken(1);Check(tickets[i]!=0);}
foreach(var ticket in tickets)Check(many.AcknowledgeReclaimToken(ticket));
Check(many.Used==0);
Console.WriteLine("NET_PRIMITIVE_TICKET_PASS operations=8204 stale_foreign_duplicate=3");
