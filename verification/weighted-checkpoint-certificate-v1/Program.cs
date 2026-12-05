// Standalone weighted checkpoint reference; not integrated into guest lowering.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
record Block(ulong Cost, bool Cut, int[] Next);
static class Program {
 static ulong[]? Certificate(Block[] blocks, ulong budget) {
  int n=blocks.Length;if(n==0||n>4096||budget==0)return null;
  var degree=new int[n];var rank=new ulong[n];var ready=new List<int>();int edges=0;
  foreach(var b in blocks){if(b.Cost==0||b.Cost>budget)return null;
   foreach(int w in b.Next){if(w<0||w>=n||++edges>65536)return null;if(!b.Cut)degree[w]++;}}
  for(int v=0;v<n;v++)if(degree[v]==0)ready.Add(v);
  for(int i=0;i<ready.Count;i++){int v=ready[i];var b=blocks[v];if(b.Cost>budget-rank[v])return null;ulong end=rank[v]+b.Cost;
   if(!b.Cut)foreach(int w in b.Next){rank[w]=Math.Max(rank[w],end);if(--degree[w]==0)ready.Add(w);}}
  return ready.Count==n?rank:null;
 }
 static bool Oracle(Block[] blocks,ulong budget) {
  bool Visit(int v,BigInteger spent,int seen){if((seen&(1<<v))!=0)return false;var b=blocks[v];var end=spent+b.Cost;if(end>budget)return false;return b.Cut||b.Next.All(w=>Visit(w,end,seen|(1<<v)));}
  return Enumerable.Range(0,blocks.Length).All(v=>Visit(v,0,0));
 }
 static Block B(ulong cost,bool cut,params int[] next)=>new(cost,cut,next);
 static void Require(bool ok){if(!ok)throw new Exception("weighted certificate mismatch");}
 static void Main(){
  int cases=0,accepted=0;
  for(int g=0;g<512;g++)for(int mask=0;mask<8;mask++)for(int cost=0;cost<8;cost++){
   var bs=Enumerable.Range(0,3).Select(v=>B((ulong)(1+((cost>>v)&1)),(mask&(1<<v))!=0,Enumerable.Range(0,3).Where(w=>(g&(1<<(3*v+w)))!=0).ToArray())).ToArray();
   for(ulong budget=1;budget<=6;budget++){var rank=Certificate(bs,budget);Require((rank!=null)==Oracle(bs,budget));cases++;if(rank is null)continue;accepted++;
    for(int v=0;v<3;v++){ulong end=rank[v]+bs[v].Cost;Require(end<=budget);if(!bs[v].Cut)foreach(int w in bs[v].Next)Require(rank[w]>=end);}}
  }
  Require(cases==196608);
  Require(Certificate(new[]{B(1,false,0)},6)==null);
  Require(Certificate(new[]{B(1,true,0)},1)?.SequenceEqual(new ulong[]{0})==true);
  Require(Certificate(new[]{B(2,false,1),B(2,true)},3)==null);
  Require(Certificate(new[]{B(2,false,1,1),B(2,true)},4)?.SequenceEqual(new ulong[]{0,2})==true);
  Require(Certificate(new[]{B(1,true,1)},3)==null);
  Require(Certificate(new[]{B(0,true)},3)==null);
  Require(Certificate(new[]{B(1,false)},0)==null);
  Require(Certificate(new[]{B(1,false,1),B(1,false,1)},6)==null);
  Require(Certificate(new[]{B(ulong.MaxValue,false,1),B(1,true)},ulong.MaxValue)==null);
  Require(Certificate(new[]{B(1,true,-1)},3)==null);
  Require(Certificate(Enumerable.Repeat(B(1,true),4097).ToArray(),1)==null);
  Require(Certificate(new[]{B(1,true,new int[65537])},1)==null);
  Console.WriteLine($"WEIGHTED_CERTIFICATE_PASS cases={cases} accepted={accepted} rejected={cases-accepted} controls=12");
 }
}
