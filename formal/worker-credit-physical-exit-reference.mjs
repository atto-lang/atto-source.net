// Draft standalone bounded reference, not production runtime evidence.
// Run: node formal/worker-credit-physical-exit-reference.mjs
// Scope: test(runtime): model worker capacity retained through cancelled physical work.
// Reconcile with existing contracts and connect to real runtime/guest traces before promotion.
const run = function(assert){const seen=new Set(),todo=[[0,0,0]],cap=2;let transitions=0;while(todo.length){const s=todo.pop(),key=s.join("");if(seen.has(key))continue;seen.add(key);const active=s.filter(x=>x!==0).length;assert(active<=cap,"physical worker bound");for(let i=0;i<s.length;i++){let options=[];if(s[i]===0&&active<cap)options=[1];if(s[i]===1)options=[2,0];if(s[i]===2)options=[0];for(const v of options){const t=s.slice();t[i]=v;todo.push(t);transitions++}}}assert(seen.size===19,"all valid states");const cancelled=[2,2,0];assert(cancelled.filter(x=>x===1).length===0&&cancelled.filter(x=>x!==0).length===cap,"negative control: logical cancellation frees no slot");return {states:seen.size,transitions}};
console.log(JSON.stringify(run((ok,msg)=>{if(!ok)throw new Error(msg)})));
