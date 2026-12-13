import assert from 'node:assert/strict';
import {join} from 'node:path';
import {readFileSync} from 'node:fs';
import {read,write,drive,open,judgeKey} from './prepare.mjs';
import {evaluateClock,ledger} from './ledger.mjs';
import {unpack,digest,freeze} from '../dataset.mjs';

const [dir,grade,reportFile,visualFile]=process.argv.slice(2).map(drive);
const {aligned,clock,hist}=unpack(join(grade,'Arior-原卡与回归标注.html'));
const a=open(join(dir,'criteria.local'),judgeKey);
const inv=read(join(dir,'inventory.json'));
assert(a.original===freeze(aligned).version && inv.version===a.version && a.input===inv.input);
const report=read(reportFile);
const record=ledger(a,report);
const view=evaluateClock(a.catalog,clock,aligned);
const native=open(visualFile,'Arior.CardLab.DateOnly.v1');
const shots=native.frames;
const workshop='A-0044';
function validateFrame(frame){
  assert(frame.w>10&&frame.h>10&&frame.png.startsWith('iVBORw0KGgo'),'Missing native frame');
  const bytes=Buffer.from(frame.png,'base64');
  assert(bytes.length>1000&&bytes.readUInt32BE(16)>0&&bytes.readUInt32BE(20)>0);
}
for(const row of view.cases){
  row.states.forEach(({at},i)=>{
    const f=shots.find(x=>x.id===row.id&&x.phase===['before','exact','after'][i]);
    assert(f&&Date.parse(at)===Date.parse(f.at),'UI clock version mismatch');
    validateFrame(f);
  });
}
const end=phase=>shots.find(x=>x.phase===phase && x.id===workshop);
for(const phase of ['running','finished','rewind'])validateFrame(end(phase));
assert(shots.length===view.cases.length*3+3 && Date.parse(end('running').at)+1000===Date.parse(view.finish) &&
  Date.parse(end('finished').at)===Date.parse(view.finish)&&Date.parse(end('rewind').at)===Date.parse(end('running').at));
for(const x of [native.choices.empty,native.choices.selected]){
  validateFrame(x);
  assert(x.boxes.length===6&&x.boxes.every(b=>b.w>0&&b.h>0&&b.x>=0&&b.y>=0&&b.x+b.w<=x.w&&b.y+b.h<=x.h));
}
assert(native.choices.empty.w===native.choices.selected.w&&native.choices.empty.h===native.choices.selected.h);
assert(native.choices.empty.boxes.every((b,i)=>b.title===native.choices.selected.boxes[i].title));
const rows=a.catalog.map(c=>{
  const assignments=record.rows.find(r=>r.id===c.id);
  const sample=aligned.cases.find(x=>x.id===c.id);
  const evidence=hist.find(x=>x.id===c.id);
  const counts=c.steps.map(s=>s.channel);
  return {id:c.id,role:c.role,kind:c.kind,title:sample.title||evidence.label,assessment:c.feedback?.vote||null,
    issue:c.issue,observed:c.observedInReference,packets:[...new Set(record.packets.filter(p=>p.steps.some(k=>k.startsWith(c.id+'/'))).map(p=>p.batch))],
    sources:c.role==='ui'?sample.input.batches.flatMap(x=>x.messages).length:c.steps.length,
    channels:[...new Set(counts)],native:c.steps.some(x=>x.offset),web:c.steps.some(s=>s.web),
    reply:c.steps.some(s=>s.reply), checks:c.checks.map(k=>{
      const assign=assignments?.checks.find(x=>x.key===k.key);
      return {n:k.after,must:k.must,avoid:k.avoid,mode:assign?.mode??'ui',probe:assign?.probe??null};
    }),observations:assignments?.observations??[]};
});
const released=new Set(rows.map(x=>x.id));
assert(shots.every(f=>released.has(f.id)));
const dashboard={overview:a.overview,totals:record.totals,signature:report.runs[0].fingerprint.slice(0,12),
  rows,view,images:shots.filter(x=>x.phase!=='rewind'),choices:native.choices};
const body=JSON.stringify(dashboard).replaceAll('<','\\u003c').replaceAll('\u2028','\\u2028').replaceAll('\u2029','\\u2029');
const load=f=>readFileSync(new URL(f,import.meta.url),'utf8');
const page=load('view.html').replace('/* CSS */',()=>load('view.css')).replace('/* PAGE */',()=>load('view.js'))
  .replace('/* PAYLOAD */',()=>body);
const receipt={...record,staticFrames:shots.length,visualInput:digest(readFileSync(visualFile)),boundaries:view.cases.map(c=>({id:c.id,states:c.states})),
  originalTimes:view.timepoints,checksums:{html:digest(page),runs:digest(readFileSync(reportFile))}};
write(join(dir,'offline-runs.json'),readFileSync(reportFile));
write(join(dir,'baseline.json'),JSON.stringify(receipt,null,2));
write(join(dir,'回放与基线.html'),page);
console.log(JSON.stringify({rounds:record.trials.length,checks:record.totals,frames:shots.length,page:receipt.checksums.html.slice(0,12)}));
