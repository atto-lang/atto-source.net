import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
const root=fileURLToPath(new URL('../',import.meta.url));
const compiler=path.join(root,'compiler/Atto.Cil.Compiler/Atto.Cil.Compiler.csproj');
const dir=fs.mkdtempSync(path.join(os.tmpdir(),'atto-net-utf16-'));
const src=path.join(dir,'guest.atto'), dll=path.join(dir,'AttoGuest.dll');
const run=(cmd,args,timeout=300000)=>{
  const r=spawnSync(cmd,args,{timeout,maxBuffer:16<<20});assert.ifError(r.error);assert.equal(r.signal,null);return r;
};
const ok=(cmd,args)=>{const r=run(cmd,args);assert.equal(r.status,0,r.stdout.toString()+r.stderr.toString());return r;};
const source=body=>'pub fnc main(): int {\n'+body+'\nreturn 42;\n}\n';
const records=[["@|hello|","hello"],["@@EOF|α😀 | caféEOF|","α😀 | café"],["@@EOF|A EOF\\| BEOF|","A EOF| B"],["@|\\${not_code}|","${not_code}"],["@||",""],["@@Q|A\r\nB Q|","A\r\nB "],["@@${|${\\|${|","${|"],["@@{|\\${|","$"],["@@333|quotes \" and // not comment333|","quotes \" and // not comment"]];
const expected=Buffer.from(records.map(([,v])=>v+'\n').join(''),'utf8');
try{
  ok('dotnet',['build',compiler,'-c','Release']);
  const compile=(...args)=>run('dotnet',['run','--project',compiler,'-c','Release','--no-build','--',...args]);
  fs.writeFileSync(src,source(records.map(([lit])=>'stdio.println('+lit+');').join('\n')));
  const compiled=compile(src,dll,'--allow-stdio');assert.equal(compiled.status,0,compiled.stderr.toString());
  const work=path.join(dir,'host');fs.mkdirSync(work);fs.copyFileSync(dll,path.join(work,'AttoGuest.dll'));
  const project=path.join(work,'Host.csproj');
  fs.writeFileSync(project,'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><InvariantGlobalization>true</InvariantGlobalization></PropertyGroup><ItemGroup><Reference Include="AttoGuest"><HintPath>AttoGuest.dll</HintPath><Private>true</Private></Reference></ItemGroup></Project>');
  fs.writeFileSync(path.join(work,'Program.cs'),'System.Console.OutputEncoding = new System.Text.UTF8Encoding(false, true); return checked((int)AttoGenerated.Functions.main());');
  const check=r=>{assert.equal(r.status,42);assert.deepEqual(r.stdout,expected);assert.equal(r.stderr.length,0);};
  const jit=path.join(dir,'jit'),aot=path.join(dir,'aot');
  ok('dotnet',['build',project,'-c','Release','-o',jit]);check(run('dotnet',[path.join(jit,'Host.dll')]));
  ok('dotnet',['publish',project,'-c','Release','-r','linux-x64','-p:PublishAot=true','-o',aot]);
  const isolated=path.join(dir,'isolated');fs.mkdirSync(isolated);const exe=path.join(isolated,'Host');fs.copyFileSync(path.join(aot,'Host'),exe);fs.chmodSync(exe,0o755);
  assert.equal(fs.readFileSync(exe).subarray(0,4).toString('hex'),'7f454c46');check(run(exe,[]));
  const bad=[["stdio.print(@|${1}|);","E_PIPE_TEMPLATE_INTERPOLATION_UNSUPPORTED"],["stdio.print(@@bad tag|x|);","E_PIPE_TEMPLATE_TAG_CHAR"],["stdio.print(@@|x|);","E_PIPE_TEMPLATE_OPENER"],["stdio.print(@@EOF|x eof|);","E_PIPE_TEMPLATE_UNTERMINATED"],["stdio.print(@|\u202e|);","E_SOURCE"],["stdio.print(@|ééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééé|);","E_LIMIT"],["stdio.print(@@xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx|payload|);","E_PIPE_TEMPLATE_FENCE_LIMIT"]].map(([body,diag])=>[source(body),diag]);
  for(const [badSource,diagnostic] of bad){
    fs.writeFileSync(src,badSource);fs.rmSync(dll,{force:true});
    const r=compile(src,dll,'--allow-stdio');assert.equal(r.status,2,r.stderr.toString());assert.ok(r.stderr.toString().includes(diagnostic),r.stderr.toString());assert.ok(!fs.existsSync(dll));assert.ok(!fs.existsSync(dll+'.tmp'));
  }
  fs.writeFileSync(src,source('stdio.print(@|hello|);'));
  const denied=compile(src,dll);assert.equal(denied.status,2);assert.ok(denied.stderr.toString().includes('E_PERMISSION'));assert.ok(!fs.existsSync(dll));
  console.log('NET_PIPE_TEMPLATE_STATIC_PASS records=9 coreclr=1 nativeaot=1 negative=7 permission_denials=1');
}finally{fs.rmSync(dir,{recursive:true,force:true});}
