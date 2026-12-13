import {spawnSync} from 'node:child_process';
import {existsSync,readFileSync,writeFileSync,realpathSync,mkdirSync} from 'node:fs';
import {resolve,join} from 'node:path';
import {fileURLToPath} from 'node:url';
import assert from 'node:assert/strict';
import {unpack,digest} from '../dataset.mjs';
import {compile} from './compile.mjs';

export const read=f=>JSON.parse(readFileSync(f,'utf8').replace(/^\uFEFF/,''));
export function drive(f){
  assert(/^D:\\/i.test(resolve(f)) && /^D:\\/i.test(realpathSync(f)),'Expected local path on D');
  return f;
}
export function write(f,bytes){
  if(!existsSync(f)) writeFileSync(f,bytes,{flag:'wx'});
  assert(digest(readFileSync(drive(f)))===digest(bytes),'Existing output differs, choose a fresh directory');
}
function run(command,args,input){
  const r=spawnSync(command,['-NoProfile','-NonInteractive',...args],{input,windowsHide:true,maxBuffer:128*1024*1024});
  if(r.status!==0)throw Error('Local data preparation failed: '+r.status);
  return r.stdout;
}
function protect(bytes,mode,label){
  assert(['Protect','Unprotect'].includes(mode)&&/^Arior\.[a-z0-9.]+$/i.test(label));
  const src="$ErrorActionPreference='Stop';Add-Type -AssemblyName System.Security;"+
   "$b=[Convert]::FromBase64String([Console]::In.ReadToEnd());"+
   "$v=[Security.Cryptography.ProtectedData]::"+mode+"($b,[Text.Encoding]::UTF8.GetBytes('"+label+"'),'CurrentUser');"+
   "[Console]::Write([Convert]::ToBase64String($v))";
  return Buffer.from(run('powershell.exe',['-Command',src],bytes.toString('base64')).toString(),'base64');
}
export function seal(f,bytes,label){
  if(!existsSync(f)) writeFileSync(f,protect(bytes,'Protect',label),{flag:'wx'});
  const decoded=protect(readFileSync(drive(f)),'Unprotect',label);
  assert(decoded.equals(bytes),'Encrypted data mismatch, use a new directory');
}
export function open(f,label){return JSON.parse(protect(readFileSync(drive(f)),'Unprotect',label).toString());}
export const judgeKey='Arior.Baseline.Judge.v2',inputKey='Arior.Baseline.Input.v2';
export function prepare(cal,pending,pairs,out,pwsh,revision){
  for(const p of [cal,pending,pairs])drive(p);
  assert(/^D:\\/i.test(resolve(out)));
  if(!existsSync(out)){drive(resolve(out,'..'));mkdirSync(out);}
  drive(out);
  const manifest=read(join(cal,'题库清单.json')),plan=read(join(cal,'回放分组.json'));
  const feedback=read(join(cal,'Arior-反馈-'+manifest.version.slice(0,8)+'.json'));
  const grade=resolve(cal,'..');
  const {aligned,clock}=unpack(join(grade,'Arior-原卡与回归标注.html'));
  const inventory=JSON.parse(run(pwsh,['-File',fileURLToPath(new URL('Resolve-Sources.ps1',import.meta.url)),grade,pending,pairs]).toString());
  const {payload,artifact}=compile({aligned,clock,manifest,plan,feedback,inventory,sourceRevision:revision});
  const summary={...artifact.overview,input:artifact.input,version:artifact.version,feedback:artifact.feedback,partition:artifact.partition,
    gate:'offline-only',kind:'input-preflight',liveScores:null,revision};
  seal(join(out,'inputs.local'),Buffer.from(JSON.stringify(payload)),inputKey);
  seal(join(out,'criteria.local'),Buffer.from(JSON.stringify(artifact)),judgeKey);
  write(join(out,'inventory.json'),JSON.stringify(summary,null,2));
  console.log(JSON.stringify({...artifact.overview,revision,version:artifact.version.slice(0,12)}));
}
if(process.argv[1]===fileURLToPath(import.meta.url))prepare(...process.argv.slice(2));
