import assert from 'node:assert/strict';
import {digest,images} from './dataset.mjs';

// Build before scoring. Only opaque keys and counts leave this function. Group every
// representation of a source together, including UI copies and co-dispatched work.
export function partition(cases, calibration, schedule, dataset) {
  const byId=new Map(cases.map(c=>[c.id,c]));
  const model=cases.filter(c=>c.role==='model');
  const voters=new Set(calibration);
  assert(byId.size===cases.length && voters.size===calibration.length && voters.size>0 &&
    calibration.every(id=>byId.has(id)) && model.length>=2 && dataset,'Check case identities');
  assert(schedule.Mode==='metadata-only' && schedule.ArrivalBasis==='published-time-proxy','Wrong clock');
  const receipts=new Map();
  const tags=new Map(), roots=new Map();
  function root(id){
    if(!roots.has(id)) roots.set(id,id);
    const parent=roots.get(id);
    if(parent===id) return id;
    const result=root(parent);
    roots.set(id,result);
    return result;
  }
  function join(id,key) {
    if(tags.has(key)) roots.set(root(id),root(tags.get(key)));
    else tags.set(key,id);
  }
  const imageCases=new Set(),unclassified=new Set(),community=new Set();
  for (const c of cases) {
    for (const id of [c.id,...(c.aliases??[]),c.sharedWith].filter(Boolean))
      join(c.id,'alias:'+id);
    const messages=c.input.batches.flatMap(b=>b.messages);
    for (const [i,m] of messages.entries()) {
      if(c.role==='model') receipts.set(c.id+'/'+(i+1),c.id);
      // Message IDs may start at 1 in *every* case.
      join(c.id,'source:'+digest([m.group,m.at,m.sender_id,m.text]));
      const text=(m.text??'').normalize('NFKC').replace(/\s+/gu,'').replace(/\d{1,4}[-/.月]\d{1,2}(?:[-/.]\d{1,2})?日?/gu,'#');
      if(text.length>=16) join(c.id,'text:'+digest(text));
      for(const key of [...images(m),m.fileSha].filter(Boolean)) join(c.id,'blob:'+key);
      if(images(m).length || c.requiresImage) imageCases.add(c.id);
    }
  }
  function claim(key){
    assert(receipts.has(key),'Unexpected or duplicate clock key');
    const id=receipts.get(key);
    receipts.delete(key);
    return id;
  }
  const packets=schedule.Batches.map(({Steps},i)=>{
    assert(Steps.length>0,'Empty dispatch');
    for(const key of Steps) join(claim(key),'packet:'+i);
    return [...Steps];
  });
  for(const {Key,Channel} of schedule.Excluded){
    assert(['community','unknown'].includes(Channel),'Missing channel classification');
    (Channel==='unknown'?unclassified:community).add(claim(Key));
  }
  assert(receipts.size===0 && packets.flat().length===schedule.Official,'Incomplete clock inventory');
  const units=new Map();
  for(const c of cases){
    const key=root(c.id);
    if(!units.has(key)) units.set(key,[]);
    units.get(key).push(c);
  }
  const groups=[...units.values()].map(members=>{
    const rows=members.filter(x=>x.role==='model');
    const ids=members.map(c=>c.id).sort();
    return {ids,n:rows.length,seen:ids.some(id=>voters.has(id)),
      blocked:ids.some(id=>unclassified.has(id)),categories:[...new Set(rows.flatMap(c=>['kind:'+c.kind,'suite:'+c.suite]))],
      tie:digest(['arior.reserve.v1',ids])};
  });
  // Target one fifth. Prefer coverage of scarce categories, retaining a development
  // example in each if possible. Never break source groups just to fill a quota.
  const target=Math.max(1,Math.round(model.length/5));
  const pool=groups.filter(g=>g.n && !g.seen && !g.blocked);
  const assigned=new Set(), covered=new Set();
  const frequency=k=>groups.filter(g=>g.categories.includes(k)).length;
  const score=g=>g.categories.reduce((n,k)=>n+(covered.has(k)?0:1/frequency(k)),0)/g.n;
  const remaining=g=>g.categories.reduce((n,k)=>{
    const goal=model.filter(c=>'kind:'+c.kind===k || 'suite:'+c.suite===k).length*target/model.length;
    return n+Math.max(0,goal-[...assigned].filter(x=>x.categories.includes(k)).length);
  },0)/g.n;
  let size=0;
  while(size<target) {
    const eligible=pool.filter(g=>!assigned.has(g)&&g.n<=target-size &&
      g.categories.every(k=>groups.some(x=>x!==g&&!assigned.has(x)&&x.categories.includes(k))));
    eligible.sort((a,b)=>score(b)-score(a)||remaining(b)-remaining(a)||a.tie.localeCompare(b.tie));
    if(!eligible.length) break;
    const winner=eligible[0];
    assigned.add(winner);
    size+=winner.n;
    for(const k of winner.categories) covered.add(k);
  }
  const reserve=new Set([...assigned].flatMap(g=>g.ids));
  const verify=xs=>model.filter(c=>xs.has(c.id)).map(c=>c.id).sort();
  const holdout=verify(reserve);
  const development=model.filter(c=>!reserve.has(c.id)).map(c=>c.id).sort();
  assert(holdout.length && development.length && calibration.every(id=>!reserve.has(id)),'No isolated reserve');
  const plan={format:'arior.partition.v1',dataset,calibration:[...calibration],development,holdout,
    withheldUi:cases.filter(c=>c.role==='ui'&&reserve.has(c.id)).map(c=>c.id).sort(),
    linkedGroups:groups.filter(g=>g.ids.length>1).map(g=>g.ids),requireImageReview:verify(imageCases),
    requireChannelReview:verify(unclassified),includesCommunity:verify(community),
    clock:{basis:schedule.ArrivalBasis,officialPackets:packets,excluded:schedule.Excluded.map(({Key,Channel})=>({Key,Channel}))}};
  return {...plan,version:digest(plan)};
}
