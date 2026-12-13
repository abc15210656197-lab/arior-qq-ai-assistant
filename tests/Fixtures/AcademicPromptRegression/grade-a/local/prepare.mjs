import {readFileSync,writeFileSync,existsSync,realpathSync,mkdirSync} from 'node:fs';
import {resolve,join} from 'node:path';
import {spawnSync} from 'node:child_process';
import assert from 'node:assert/strict';
import {digest,unpack,freeze,evidenceAt,asOf} from './dataset.mjs';

const [input,target]=process.argv.slice(2);
assert(input&&target,'Expected local archive path and output directory on D:');
const out=resolve(target);
assert(/^D:\\/i.test(out)&&/^D:\\/i.test(realpathSync(input)));
mkdirSync(out,{recursive:true});
assert(/^D:\\/i.test(realpathSync(out)));
const {aligned,clock,hist,scans,workshop}=unpack(input);
const dataset=freeze(aligned);
const ids=[45,50,23,55,44,14,69,46,25,62,34,70];
const cards=ids.map(n=>{
  const i=hist.findIndex(h=>h.id==='A-'+String(n).padStart(4,'0'));
  assert(i>=0);
  const s=aligned.cases[i], view=scans[i], row=dataset.rows[i];
  const pair=n===45||n===46;
  const focus=pair?view.slice(1):view;
  assert(focus.length,'No reference '+s.id);
  const {messages,pictures}=evidenceAt(s,aligned.originals,row.stages.at(-1).received);
  return {id:s.id,role:s.role,kind:s.kind,fp:digest([row.fingerprint,view,hist[i].note,n===44?workshop:null]),
    origin:pair?'存档副本 · 合并后':hist[i].rebuilt?'存档复现':'历史原卡',
    focus,prior:pair?[view[0]]:[],note:hist[i].note,
    messages:messages.map(m=>({text:m.text,at:m.at,file:m.attachment_description,images:m.imageShas?.length?m.imageShas:m.imageSha?[m.imageSha]:[]})),pictures};
});
const version=digest([dataset.version,cards.map(c=>c.fp)]);
const bundle={version,dataset:dataset.version,cards,workshop};
const safe=JSON.stringify(bundle).replaceAll('<','\\u003c').replaceAll('\u2028','\\u2028').replaceAll('\u2029','\\u2029');
const src=file=>readFileSync(new URL(file,import.meta.url),'utf8');
const html=src('./review.html').replace('/* STYLE */',()=>src('./review.css'))
  .replace('/* DATA */',()=>safe).replace('/* LOGIC */',()=>src('./review.js'));
const files=['开始校准.html','评审标准.local','题库清单.json'].map(x=>join(out,x));
assert(files.every(f=>!existsSync(f)),'Use a fresh output folder. Existing review pages must not be replaced.');
const final=asOf(dataset,clock.at(-1).at);
assert(final.rows.length===dataset.rows.filter(x=>x.role==='model').length);
const total=xs=>xs.reduce((s,x)=>s+x,0);
const report={format:dataset.format,dataset:dataset.version,version,
  all:dataset.rows.length,observations:clock.length,model:final.rows.length,
  batches:total(final.rows.map(x=>x.stages.length)),steps:total(final.rows.map(x=>x.checks.length)),
  reviewedByUser:0,calibration:cards.map(({id,fp,role})=>({id,fp,role})),
  inventory:dataset.rows.map(({id,role,fingerprint,stages,checks})=>({id,role,fingerprint,batches:stages.length,checks:checks.length}))};
// The private judge key is sealed at rest. No plaintext answers are written alongside model inputs.
const seal=spawnSync('powershell.exe',['-NoProfile','-NonInteractive','-Command',
  "$ErrorActionPreference='Stop';Add-Type -AssemblyName System.Security; $v=[Convert]::FromBase64String([Console]::In.ReadToEnd()); $b=[Security.Cryptography.ProtectedData]::Protect($v,[Text.Encoding]::UTF8.GetBytes('Arior.JudgeKeys.v1'),'CurrentUser'); [Console]::Write([Convert]::ToBase64String($b))"],
  {input:Buffer.from(JSON.stringify(final)).toString('base64'),encoding:'utf8',maxBuffer:4*1024*1024,windowsHide:true});
assert(seal.status===0&&seal.stdout.trim().length>100,'Cannot protect judge keys');
writeFileSync(files[1],Buffer.from(seal.stdout.trim(),'base64'),{flag:'wx'});
writeFileSync(files[2],JSON.stringify(report,null,2),{flag:'wx'});
writeFileSync(files[0],html,{flag:'wx'});
console.log(JSON.stringify({calibration:cards.length,model:report.model,checks:report.steps,batches:report.batches,observations:report.observations,version:version.slice(0,12)}));
