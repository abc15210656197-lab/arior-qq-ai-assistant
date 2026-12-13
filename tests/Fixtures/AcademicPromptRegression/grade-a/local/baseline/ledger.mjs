import assert from 'node:assert/strict';
import {digest} from '../dataset.mjs';

const time=s=>Date.parse(s);
const iso=ms=>new Date(ms+28800000).toISOString().slice(0,19)+'+08:00';
const cmp=(a,b)=>time(a.at)-time(b.at);
const same=(a,b)=>JSON.stringify(a)===JSON.stringify(b);

export function evaluateClock(catalog,clock,aligned){
  const frames=new Map(clock.map(f=>[time(f.at),f]));
  assert(frames.size===clock.length && clock.every((t,i)=>!i||cmp(t,clock[i-1])>0));
  const allowed=new Map(catalog.map(x=>[x.id,x]));
  const scenarios=aligned.cases.filter(x=>allowed.has(x.id));
  const byId=new Map(scenarios.map(x=>[x.id,x]));
  for(const f of clock){
    for (const card of f.cards){
      if(!allowed.has(card.id))continue;
      const row=byId.get(card.id);
      assert(time(row.input.batches[0].at)<=time(f.at),'Reference card before its source');
    }
  }
  const cases=scenarios.filter(s=>s.kind==='signup').map(s=>{
    const deadline=time(s.at);
    const states=[-1,0,1].map(sec=>{
      const stamp=deadline+sec*1000;
      const frame=frames.get(stamp);
      const card=frame?.cards.find(x=>x.id===s.id);
      assert(card?.closed===(sec>0) && card?.ask===true,'Registration boundary '+s.id);
      return {at:frame.at,virtual:iso(time(aligned.anchor)+sec*1000),closed:card.closed};
    });
    return {id:s.id,deadline:s.at,states,sessions:(s.sessions??[]).map(o=>{
      if(!o.end)return {at:o.at,end:null};
      const end=o.at.slice(0,11)+o.end+':00+08:00';
      assert(time(end)>time(o.at),'Invalid slot');
      return {at:o.at,end};
    })};
  });
  const w=cases.find(x=>x.id==='A-0044');
  assert(w&&w.sessions.length===6&&w.sessions.every(s=>s.end));
  const slots=Object.values(Object.groupBy(w.sessions,s=>s.at)).map(a=>({at:a[0].at,end:a[0].end,n:a.length}));
  const finish=Math.max(...w.sessions.map(s=>time(s.end)));
  assert(same(slots.map(o=>o.n),[4,1,1]) && frames.has(finish) && frames.has(finish-1000),'Workshop edge absent');
  const ui=scenarios.filter(x=>x.role==='ui');
  for(const s of ui){
    const seen=clock.some(f=>f.cards.some(c=>c.id===s.id));
    const visited=s.input.batches.every((b,i)=>clock.some(f=>time(f.at)>=time(b.at)&&
      (i===s.input.batches.length-1||time(f.at)<time(s.input.batches[i+1].at))));
    assert(visited,'Skipped UI stage '+s.id);
    // A proposal or a deliberate absence can have no card at all.
    allowed.get(s.id).observedInReference=seen;
  }
  return {timepoints:frames.size,anchor:aligned.anchor,cases,slots,finish:iso(finish),ui:ui.length};
}

// Distinguish a natural observation after a complete packet from the optional
// prefix flush. The latter must never be counted as a second production success.
export function bind(artifact,run){
  const model=artifact.catalog.filter(c=>c.role==='model');
  const steps=model.flatMap(c=>c.steps),byId=new Map(steps.map(s=>[s.id,s]));
  const byReceipt=new Map(),probes=new Map();
  const packets=run.packets.map((p,i)=>{
    assert(p.receipts?.length && p.request.evidence>=p.receipts.length && p.request.fingerprint?.length===64,
      'Unknown packet contents');
    let offset;
    const rows=p.receipts.map(id=>{
      const s=byId.get(id);
      assert(s && !byReceipt.has(id) && s.channel===p.channel && time(p.at)>=time(s.sourceAt),'Receipt binding failed');
      if(offset!==undefined)assert(offset===s.offset,'Incompatible clocks');
      offset=s.offset;
      byReceipt.set(id,{n:i+1,at:time(p.at)+offset*86400000});
      return s;
    });
    assert(rows.filter(s=>s.file).length===p.documents && rows.reduce((n,s)=>n+s.images,0)===p.request.pictures,'Media missing');
    return {batch:i+1,at:iso(time(p.at)+offset*86400000),via:p.channel,steps:rows.map(s=>s.key),
      evidence:p.request.evidence,images:p.request.pictures,files:p.documents,context:p.context};
  });
  assert(steps.length===byReceipt.size,'Unprocessed input');
  for(const [i,p] of run.prefixes.entries()){
    const end=byId.get(p.through);
    assert(end && !probes.has(p.through),'Unexpected prefix');
    const receipts=p.requests.flatMap(x=>x.receipts);
    assert(receipts.includes(p.through)&&receipts.length===new Set(receipts).size &&
      receipts.every(id=>byId.has(id)&&time(byId.get(id).at)<=time(end.at)),'Future evidence in a prefix');
    for (const request of p.requests)assert(request.request.fingerprint.length===64 && request.request.evidence>0);
    probes.set(p.through,{probe:i+1,receipts});
  }
  const rows=model.map(c=>{
    const events=c.steps.map(s=>byReceipt.get(s.id));
    const checks=c.checks.map(k=>{
      const first=c.steps.slice(0,k.after);
      const at=Math.max(...events.slice(0,k.after).map(v=>v.at));
      const shadow=events.slice(k.after).some(e=>e.at<=at);
      const probe=probes.get(first.at(-1).id);
      if(shadow)assert(probe && first.every(s=>probe.receipts.includes(s.id)) &&
        c.steps.slice(k.after).every(s=>!probe.receipts.includes(s.id)), 'No isolated prefix for '+k.key);
      return {key:k.key,after:k.after,mode:shadow?'prefix':'natural',at:iso(at),
        packets:[...new Set(events.slice(0,k.after).map(x=>x.n))],probe:shadow?probe.probe:null};
    });
    // Carry the active constraint through later reminders, without double-counting it.
    const observations=[...new Set(events.map(e=>e.at))].sort((a,b)=>a-b).map(at=>{
      const covered=events.map(e=>e.at<=at);
      const n=covered.includes(false)?covered.indexOf(false):covered.length;
      return {at:iso(at),received:covered.filter(Boolean).length,prefix:n,active:c.checks.filter(k=>k.after<=n).at(-1)?.key??null};
    });
    return {id:c.id,kind:c.kind,checks,observations};
  });
  return {packets,rows};
}

export function ledger(artifact,runReport){
  const {version,...body}=artifact;
  assert(digest(body)===version && runReport.mode==='offline-only' && runReport.input===body.input &&
    runReport.modelCalls===0 && runReport.scored===0 && runReport.runs.length===3,'Wrong run or input');
  const first=runReport.runs[0];
  for(const [i,r] of runReport.runs.entries()){
    assert(r.round===i+1 && r.fingerprint===first.fingerprint &&
      digest({records:r.packets,prefixes:r.prefixes})===r.fingerprint,'Inconsistent repetition');
  }
  const {packets,rows}=bind(artifact,first);
  const checks=rows.flatMap(c=>c.checks);
  assert(new Set(checks.map(k=>k.key)).size===checks.length && checks.length===artifact.catalog
    .filter(x=>x.role==='model').flatMap(c=>c.checks).length);
  const trials=runReport.runs.map(r=>({round:r.round,input:runReport.input,fingerprint:r.fingerprint,
    checks:checks.map(k=>({key:k.key,mode:k.mode,state:'not-run',hardChecks:null,evidenceIds:[],score:null}))}));
  return {format:'arior.baseline.v2',version,software:runReport.software,mode:runReport.mode,modelCalls:0,
    scores:null,packets,rows,trials,totals:{checks:checks.length,diagnostic:checks.filter(k=>k.mode==='prefix').length,
      extraProbes:first.prefixes.length,natural:checks.filter(k=>k.mode==='natural').length,
      official:packets.filter(p=>p.via==='official').length,community:packets.filter(p=>p.via==='community').length}};
}
