// Abstract bounded model; not a refinement proof of ActorArena.cs.
// Run: node verification/formal/actor-arena-capability-model.mjs
// Two pins, two allocation generations and two turn epochs. No allocator failure.
function verify() {
  const mutations = ["none","metadata-only","early-free","duplicate-release","stale-generation"];
  const results=[];
  for (const mutant of mutations) {
    const start={turn:false,retired:false,freed:false,slot:0,epoch:0,pins:0,ledger:0};
    const seen=new Set([JSON.stringify(start)]), queue=[[start,[]]];
    let edges=0, witness=null;
    for(let i=0;i<queue.length&&!witness;i++){
      const [s,path]=queue[i];
      const live=s.pins.toString(2).split("1").length-1;
      if(s.ledger!==live || (s.freed&&(!s.retired||s.turn||live!==0))) {witness=[...path,"lifetime invariant"];break;}
      const steps=[];
      const add=(name,delta)=>{const t={...s,...delta};if(t.retired&&!t.turn&&(mutant==="early-free"||t.ledger===0))t.freed=true;steps.push([name,t]);};
      if(!s.turn&&!s.retired)add("enter",{turn:true,epoch:Math.min(s.epoch+1,2)});
      if(s.turn)add("exit",{turn:false});
      if(!s.retired)add("retire",{retired:true});
      if(s.turn&&!s.retired&&s.slot===0&&s.epoch<2)add("issue generation 1",{slot:1});
      if(s.turn&&!s.retired&&s.slot===1)add("drop generation 1",{slot:2});
      if(s.turn&&!s.retired&&s.slot===2)add("issue generation 2",{slot:3});
      if(s.turn&&!s.retired&&(s.slot===1||s.slot===3)){
        const genuine=s.slot===1?1:2;
        for(const [name,id,exact] of [["genuine",genuine,true],["metadata clone",genuine,false],["stale",1,true]]){
          const expected=exact&&id===genuine;
          const accepted=(mutant==="metadata-only"||exact)&&(mutant==="stale-generation"||id===genuine);
          if(accepted!==expected){witness=[...path,name+" incorrectly "+(accepted?"accepted":"denied")];break;}
        }
      }
      if(witness)break;
      for(let p=0;p<2;p++){
        const bit=1<<p;
        if(s.turn&&!s.retired&&!(s.pins&bit)&&s.epoch===1)add("pin "+p,{pins:s.pins|bit,ledger:s.ledger+1});
        if(s.pins&bit)add("release "+p,{pins:s.pins&~bit,ledger:s.ledger-1});
        else if(mutant==="duplicate-release"&&s.epoch>0)add("duplicate release "+p,{ledger:s.ledger-1});
      }
      for(const [name,t] of steps){edges++;const key=JSON.stringify(t);if(!seen.has(key)){seen.add(key);queue.push([t,[...path,name]]);}}
    }
    if((mutant==="none")!==(!witness))throw Error("Unexpected result "+mutant);
    results.push({mutant,states:seen.size,edges,witness});
  }
  return results;
}
for (const r of verify()) console.log(JSON.stringify(r));
