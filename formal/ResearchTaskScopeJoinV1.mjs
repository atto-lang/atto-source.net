// Research draft: Model structured task-scope cancellation and join before disposal
// Structured concurrency research; complements existing continuation and cleanup proofs. Single scope, finite children, explicit disposal.
// Host-only finite oracle; NOT guest/compiler/runtime evidence or a general proof.
// Run: node formal/ResearchTaskScopeJoinV1.mjs
(function suite(){
 const check=(v,m)=>{if(!v)throw Error(m)};
 function run(events){let closing=false,disposed=false;const live=new Set(),rejected=[];for(const e of events){const [op,id]=e.split(":");if(op==="spawn"&&!closing&&!live.has(id))live.add(id);else if(op==="cancel")closing=true;else if(op==="finish"&&live.has(id))live.delete(id);else if(op==="dispose"&&closing&&live.size===0&&!disposed)disposed=true;else rejected.push(e);if(disposed&&live.size)throw Error("live child after disposal");}return {closing,disposed,live:live.size,rejected};}
 const a=run(["spawn:a","spawn:b","cancel","dispose","spawn:c","finish:a","dispose","finish:b","dispose"]);check(a.disposed&&a.live===0&&a.rejected.length===3,"join gate");
 check(!run(["spawn:a","cancel","dispose"]).disposed,"cancellation not completion");
 check(!run(["dispose"]).disposed,"requires closing");
 check(run(["cancel","dispose","dispose"]).rejected.length===1,"exactly once");
})();
console.log("host model assertions passed");
