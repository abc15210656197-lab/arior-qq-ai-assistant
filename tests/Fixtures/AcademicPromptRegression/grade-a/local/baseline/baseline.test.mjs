import test from 'node:test';
import assert from 'node:assert/strict';
import {digest} from '../dataset.mjs';
import {invertLegacyDate} from './compile.mjs';
import {ledger,bind,evaluateClock} from './ledger.mjs';

function toy(){
  const marks=['a','b'].map((id,i)=>({id,key:'test/'+(i+1),at:'2031-05-08T12:0'+i+':00+08:00',
    sourceAt:'2026-12-10T12:0'+i+':00+08:00',offset:1610,channel:'official',images:i,file:false}));
  const catalog=[{id:'test',role:'model',kind:'event',steps:marks,checks:[{key:'start',after:1},{key:'change',after:2}]}];
  const content={catalog,input:'input'};
  const artifact={...content,version:digest(content)};
  const packet={at:'2026-12-10T12:10:00+08:00',channel:'official',receipts:['a','b'],documents:0,context:0,
    request:{fingerprint:'c'.repeat(64),evidence:2,pictures:1}};
  const first={...packet,receipts:['a'],request:{...packet.request,evidence:1,pictures:0}};
  const packets=[packet],prefixes=[{through:'a',requests:[first]}];
  const fingerprint=digest({records:packets,prefixes});
  const report={mode:'offline-only',input:'input',modelCalls:0,scored:0,
    runs:[1,2,3].map(round=>structuredClone({round,fingerprint,packets,prefixes}))};
  return {artifact,report,run:report.runs[0]};
}

test('three equal preparations leave all model metrics empty',()=>{
  const {artifact,report}=toy();
  const r=ledger(artifact,report);
  assert.equal(r.scores,null);
  assert(r.trials.every(t=>t.checks.length===2&&t.checks.every(c=>c.score===null&&c.state==='not-run')));
  assert.equal(r.totals.natural,1);
  assert.equal(r.totals.diagnostic,1);
  assert.equal(r.rows[0].observations.length,1);
  assert.equal(r.rows[0].observations[0].at,'2031-05-08T12:10:00+08:00');
  assert.equal(r.rows[0].observations[0].active,'change');
});

test('normal sequential updates need no diagnostic probe',()=>{
  const {artifact,run}=toy();
  run.packets.unshift(run.prefixes[0].requests[0]);
  run.packets[1].receipts=['b'];
  run.packets[1].at='2026-12-10T12:20:00+08:00';
  run.prefixes=[];
  const {rows}=bind(artifact,run);
  assert(rows[0].checks.every(x=>x.mode==='natural'));
  assert.deepEqual(rows[0].observations.map(o=>o.active),['start','change']);
});

test('no missing prefix, swapped channels, future material, unexpected IDs, missing attachments or duplicate receipts',()=>{
  for(const alter of [
    r=>r.prefixes=[],r=>r.prefixes[0].requests[0].receipts.push('b'),
    r=>r.packets[0].receipts[1]='x',r=>r.packets[0].receipts[1]='a',r=>r.packets=[],
    r=>r.packets[0].request.pictures=0,r=>r.packets[0].channel='community',
    r=>r.packets[0].at='2024-01-01T10:05:00Z'
  ]){
    const {artifact,run}=toy();alter(run);assert.throws(()=>bind(artifact,run));
  }
});

test('never merge runs from different sources or generations',()=>{
  for(const alter of [r=>r.runs.pop(),r=>r.runs[0].round=2,r=>r.input='new',r=>r.modelCalls=1,r=>r.scored=3,
    r=>r.runs[0].packets[0].context++,r=>r.runs[2].prefixes=[]]){
    const {artifact,report}=toy();alter(report);assert.throws(()=>ledger(artifact,report));
  }
});

test('legacy picture time conversion changes only supported dates and retains links and numbers',()=>{
  const at='2031-05-08T11:00:00+08:00';
  const v=invertLegacyDate('5月8日 11:00 1.5 10-13 https://example.org/5月8日',at,1610);
  assert.equal(v.body,'12月10日 11:00 1.5 10-13 https://example.org/5月8日');
  assert.equal(v.dates.length,1);
  for(const bad of ['2月30日','截止 5.08','2031-05-08'])assert.throws(()=>invertLegacyDate(bad,at,1610));
});

test('deadline is open through the exact second and the four parallel sessions remain distinct',()=>{
  const at='2031-05-08T21:00:00+08:00';
  const id='A-0044',start=Date.parse(at);
  const sessions=[11,11,11,11,12,14].map(h=>({at:'2031-05-09T'+h+':00:00+08:00',end:(h+1)+':00'}));
  const scenarios=[{id,role:'ui',kind:'signup',at,sessions,input:{batches:[{at:new Date(start-1000).toISOString()}]}}];
  const end=Date.parse('2031-05-09T15:00:00+08:00');
  const frames=[start-1000,start,start+1000,end-1000,end].map(t=>({
    at:new Date(t).toISOString(),cards:[{id,closed:t>start,ask:true}]
  }));
  const check=()=>evaluateClock([{id}],frames,{anchor:at,cases:scenarios});
  assert.equal(check().cases[0].sessions.length,6);
  frames[1].cards[0].closed=true;assert.throws(check);
  frames[1].cards[0].closed=false;frames.pop();assert.throws(check);
});
