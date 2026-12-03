using System;
using System.Linq;
using Atto.Cil.Compiler;
using Status=Atto.Cil.Compiler.SharedReturnLifetimeV1.Status;

static class SharedReturnProof
{
    static bool Bit(int v,int i)=>(v&(1<<i))!=0;
    static void Require(bool value){if(!value)throw new Exception("independent oracle mismatch");}
    static void Main()
    {
        (int,int)[] pairs={(0,1),(0,2),(1,0),(1,2),(2,0),(2,1)};
        int[][] originSets={new[]{0},new[]{1},new[]{0,1}};
        long cases=0,accepted=0,infeasible=0,unproven=0,coincident=0;
        for(int g=0;g<64;g++){
            var edges=pairs.Where((_,i)=>(g&(1<<i))!=0).ToArray();
            var candidates=Enumerable.Range(0,8).Where(v=>edges.All(e=>!Bit(v,e.Item2)||Bit(v,e.Item1))).ToArray();
            for(int a=0;a<3;a++)for(int b=0;b<3;b++)for(int result=0;result<3;result++){
                int[] inputs={a,b};
                foreach(var origins in originSets){
                    bool universal=origins.All(i=>candidates.All(v=>!Bit(v,result)||Bit(v,inputs[i])));
                    for(int points=1;points<=2;points++){
                        ulong range=1UL<<points,lowers=points==1?range:1;
                        for(ulong u=0;u<range;u++)for(ulong w=0;w<range;w++)for(ulong uses=0;uses<range;uses++)
                        for(ulong r=0;r<lowers;r++)for(ulong s=0;s<lowers;s++){
                            ulong[] lo={r,s},up={u,w};
                            var got=SharedReturnLifetimeV1.Instantiate(points,3,inputs,result,origins,edges,lo,up,uses);
                            cases++;
                            if(!universal){
                                unproven++;if(u==w&&r==s)coincident++;
                                Require(got.Outcome==Status.UnprovenOrigin&&got.OriginSlots==0&&got.Regions.Length==0);
                                continue;
                            }
                            ulong[] expected=new ulong[3];bool feasible=true;
                            for(int p=0;p<points;p++){
                                ulong m=1UL<<p;int intersection=7;bool any=false;
                                foreach(int v in candidates){
                                    bool ok=(uses&m)==0||Bit(v,result);
                                    for(int i=0;i<2;i++){
                                        bool live=Bit(v,inputs[i]);
                                        ok&=((lo[i]&m)==0||live)&&(!live||(up[i]&m)!=0);
                                    }
                                    if(ok){any=true;intersection&=v;}
                                }
                                if(!any){feasible=false;break;}
                                for(int i=0;i<3;i++)if(Bit(intersection,i))expected[i]|=m;
                            }
                            if(feasible){
                                accepted++;ulong slots=0;foreach(int i in origins)slots|=1UL<<i;
                                Require(got.Outcome==Status.Accepted&&got.OriginSlots==slots&&got.Regions.SequenceEqual(expected));
                            }else{
                                infeasible++;Require(got.Outcome==Status.Infeasible&&got.OriginSlots==0&&got.Regions.Length==0);
                            }
                        }
                    }
                }
            }
        }
        Require((cases,accepted,infeasible,unproven,coincident)==(497664L,139320L,215496L,142848L,35712L));
        ulong high=1UL<<63;
        var full=SharedReturnLifetimeV1.Instantiate(64,2,new[]{0},1,new[]{0},new[]{(0,1)},new[]{high},new[]{high},high);
        Require(full.Outcome==Status.Accepted&&full.OriginSlots==1&&full.Regions.SequenceEqual(new[]{high,high}));
        full.Regions[0]=0;Require(full.Regions[0]==high);
        int invalid=0;
        foreach(var slots in new[]{new[]{0,0},new[]{1,1},Array.Empty<int>()}){
            try{SharedReturnLifetimeV1.Instantiate(1,2,new[]{1,1},0,slots,Array.Empty<(int,int)>(),new ulong[]{0,0},new ulong[]{1,1},0);}
            catch(ArgumentException){invalid++;}
        }
        Require(invalid==3);
        Console.WriteLine($"shared-return cases={cases} accepted={accepted} infeasible={infeasible} unproven={unproven} coincident-mask-denials={coincident}");
    }
}
