import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {mkdtempSync,readFileSync,writeFileSync,rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join,resolve} from 'node:path';
import {fileURLToPath} from 'node:url';
import {spawnSync} from 'node:child_process';
const root=fileURLToPath(new URL('../',import.meta.url));
const bytes=readFileSync(new URL('./fixtures/research-lazy-division-corpus-v1.json',import.meta.url));
assert.equal(createHash('sha1').update('blob '+bytes.length+'\0').update(bytes).digest('hex'),'327ce5e87e0dfee41702c7595cf422ecccd1ba40');
const corpus=JSON.parse(bytes);
const literal=n=>n==='-9223372036854775808'?'(-9223372036854775807 - 1)': '('+n+')';
const wrapper='pub fnc main(): int { return 0; }';
assert.equal(corpus.source.split(wrapper).length,2);
const dir=mkdtempSync(join(tmpdir(),'atto-lazy-division-'));
const good=corpus.cases.filter(c=>c.fault===null);
assert.equal(good.length,65);
// Retain choose() exactly. A wrapper checks full-width values inside the guest;
// OS exit codes are only a success/failure sentinel, not the arithmetic result.
const source=corpus.source.replace(wrapper,'pub fnc main(): int {\n'+good.map((c,i)=>'if choose('+[c.flag,c.a,c.b].map(literal).join(',')+') neq '+literal(c.expected)+' then return '+(i+1)+'; fi').join('\n')+'\nreturn 99;\n}\n');
const invoke=(cmd,args,timeout=120000)=>{const r=spawnSync(cmd,args,{cwd:root,encoding:'utf8',timeout,maxBuffer:8*1024*1024});assert.ifError(r.error);assert.equal(r.signal,null);return r;};
// Candidate strict NativeAOT positive lane. Run in a dedicated authorized checkout:
// existing publish-linux.sh rebuilds its compiler and generated assembly.
try{
 const src=join(dir,'guest.atto');writeFileSync(src,source);
 const prefix='artifacts/research-lazy-division-'+process.pid;
 for(const [id,text,expected] of [['positive',source,'99'],['wrong-oracle',source.replace(' neq '+literal(good[0].expected),' neq (43)'),'1']]){
  assert.ok(id==='positive'||text!==source);writeFileSync(src,text);
  const out=prefix+'-'+id;
  const publish=invoke('bash',['scripts/publish-linux.sh',src,out,'--structured'],900000);
  assert.equal(publish.status,0,publish.stderr);
  const exe=join(root,out,'linux-x64','oreslang-app');
  const verified=invoke('bash',['verification/assert-linux-native-release.sh',exe]);assert.equal(verified.status,0,verified.stderr);
  const guest=invoke(exe,[]);assert.equal(guest.status,0,guest.stderr);assert.equal(guest.stdout,expected+'\n');assert.equal(guest.stderr,'');
 }
 // Require actual NativeAOT publication before observing any arithmetic failure.
 const faults=corpus.cases.filter(c=>c.fault!==null);
 assert.equal(faults.length,7);
 let zeros=0,overflows=0;
 for(const [i,c] of faults.entries()){
  assert.ok(['division_by_zero','integer_overflow'].includes(c.fault));
  const text=corpus.source.replace(wrapper,'pub fnc main(): int { return choose('+[c.flag,c.a,c.b].map(literal).join(',')+'); }');
  writeFileSync(src,text);
  const out=prefix+'-fault-'+i;
  const published=invoke('bash',['scripts/publish-linux.sh',src,out,'--structured'],900000);
  assert.equal(published.status,0,published.stderr);
  const exe=join(root,out,'linux-x64','oreslang-app');
  const verified=invoke('bash',['verification/assert-linux-native-release.sh',exe]);assert.equal(verified.status,0,verified.stderr);
  const guest=invoke(exe,[]);
  assert.equal(guest.status,70,JSON.stringify(c));
  assert.equal(guest.stdout,'');
  const expected=c.fault==='division_by_zero'?'Oreslang division by zero\n':'Oreslang arithmetic overflow\n';
  assert.equal(guest.stderr,expected,JSON.stringify(c));
  if(c.fault==='division_by_zero')zeros++;else overflows++;
 }
 assert.equal(zeros,6);assert.equal(overflows,1);
 console.log('NET_NATIVEAOT_ADAPTED_GUEST positive=65 wrong-oracle-control=1 zero=6 overflow=1; host diagnostic classification, not guest Error ABI');
}finally{rmSync(dir,{recursive:true,force:true});}
