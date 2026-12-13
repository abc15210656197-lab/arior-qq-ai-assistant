import assert from 'node:assert/strict';
import {digest,freeze,images} from '../dataset.mjs';
import {collectRatings} from '../feedback.mjs';

const day=86400000;
const byId=(list,key)=>new Map(list.map(x=>[key(x),x]));
const hash=s=>digest(s).slice(0,24);
const cn=at=>new Date(Date.parse(at)+8*3600000).toISOString().slice(0,19)+'+08:00';
function checkedDate(y,m,d){
  const t=new Date(Date.UTC(y,m-1,d));
  assert(t.getUTCMonth()===m-1 && t.getUTCDate()===d,'Invalid month or day');
  return t;
}

// Only for legacy text lacking a native copy, never change images, numbers in URLs,
// scores, decimal quantities or clock times. Ambiguous date syntax is a stop.
export function invertLegacyDate(text, at, shift) {
  const year=+at.slice(0,4);
  const dates=[];
  const body=text.replace(/https?:\/\/[^\s]+|(?<!\d)(?:(20\d{2})年)?(\d{1,2})月(\d{1,2})(日|号)/gu,(s,y,m,d,suffix)=>{
    if(!m)return s;
    const t=checkedDate(+(y||year),+m,+d);
    if(!y)assert(Math.abs(t.valueOf()-Date.parse(at))<100*day,'Year cannot be inferred');
    const raw=new Date(t-shift*day);
    dates.push({shown:t.toISOString().slice(0,10),source:raw.toISOString().slice(0,10)});
    return (y?raw.getUTCFullYear()+'年':'')+(raw.getUTCMonth()+1)+'月'+raw.getUTCDate()+suffix;
  });
  assert(!body.replace(/https?:\/\/[^\s]+/g,'').match(/\d{4}[-/]\d|\d{1,2}\/\d{1,2}|(?:截止|日期|提交)\s*\d{1,2}\.\d{1,2}/u),'Unresolved legacy date syntax');
  return {body,dates};
}

export function compile({aligned,clock,manifest,plan,feedback,inventory,sourceRevision}){
  const frozen=freeze(aligned);
  const {version,...partition}=plan;
  assert(digest(partition)===version && plan.dataset===frozen.version && manifest.dataset===frozen.version,'Dataset changed');
  assert(manifest.version===digest([frozen.version,manifest.calibration.map(c=>c.fp)]),'Page changed');
  const grades=collectRatings(manifest,feedback);
  assert(!grades.pending.length && grades.completed===12,'Missing personal feedback');
  const votes=byId(grades.rows,r=>r.id);
  const dev=new Set(plan.development), hidden=new Set([...plan.holdout,...plan.withheldUi]);
  const visible=new Set([...dev,...frozen.rows.filter(x=>x.role==='ui'&&!hidden.has(x.id)).map(x=>x.id)]);
  assert(dev.size===31 && plan.holdout.length===8 && frozen.rows.every(s=>hidden.has(s.id)!==visible.has(s.id)),'Partition incomplete');
  assert(plan.linkedGroups.every(g=>g.every(x=>hidden.has(x)===hidden.has(g[0])))&&grades.rows.every(v=>visible.has(v.id)));
  const linked=new Set(plan.requireImageReview);
  for(const group of plan.linkedGroups)if(group.some(x=>linked.has(x))) for(const id of group)linked.add(id);
  const inv=byId(inventory.rows,r=>r.id+'/'+r.number);
  assert(inv.size===inventory.rows.length&&new Set(inventory.rows.map(r=>r.source)).size===inv.size);
  const versions=new Map(frozen.rows.map(s=>[s.id,s]));
  const catalog=[], material={}, mediaAudit=[], markers=[], channels={official:0,community:0};
  const messages=[], hashes=new Map(), masked=new Map(), sources=new Map();
  let fileCount=0, allImages=0, shownImages=0;
  for(const s of aligned.cases){
    const f=versions.get(s.id), mm=s.input.batches.flatMap(b=>b.messages);
    const review=votes.get(s.id);
    const row={id:s.id,role:s.role,kind:s.kind,suite:s.suite,checks:f.checks,stages:f.stages,
      feedback:review||null, issue:review?.vote==='bad'?
        (review.noted?'display-review':'historical-check'):null,
      steps:[],family:plan.linkedGroups.find(g=>g.includes(s.id))??[s.id]};
    if(s.role==='model'){
      let previous=-Infinity;
      for(const [i,m] of mm.entries()){
        const key=s.id+'/'+(i+1),r=inv.get(key);inv.delete(key);
        assert(r && r.alignedHash===digest(m.text) && m.elements.map(e=>e.text).join('')===m.text,'Body or source mismatch '+key);
        assert(Date.parse(m.at)-Date.parse(r.at)===r.shift*day && Number.isInteger(r.shift)&&
               Date.parse(m.at)>=previous && Object.hasOwn(channels,r.channel),'Invalid clock '+key);
        previous=Date.parse(m.at);
        assert(!m.fileSha||r.file,'Attachment has no verified text');
        if(r.file)fileCount++;
        const files=images(m);
        allImages+=files.length;
        assert(!files.length||linked.has(s.id),'Media clock missing');
        if(sources.has(m.group))assert(sources.get(m.group)===r.group,'Inconsistent group fingerprint');
        sources.set(m.group,r.group);
        if(!dev.has(s.id))continue;
        const native=linked.has(s.id);
        let body=m.text,edits=[];
        if(native){
          if(r.native==null)({body,dates:edits}=invertLegacyDate(m.text,m.at,r.shift));
          else body=r.native;
          if(files.length||body!==m.text)mediaAudit.push({key,assets:files.length,
            source:r.native==null?(edits.length?'inverse-month-day':'unchanged'):'archived-original',edits});
        }
        const delta=native?r.shift:0;
        const at=cn(native?r.at:m.at);
        const stamp=Date.parse(at);
        assert(stamp+delta*day===Date.parse(m.at),'Invalid virtual time');
        for(const pic of files)material[pic]=aligned.originals[pic];
        shownImages+=files.length;
        const id=hash('message/'+r.source);
        assert(!hashes.has(id),'Collision');
        hashes.set(id,true);
        // A lane has a single clock transform. Do not accidentally merge two
        // unrelated weeks that were both moved onto the same demonstration day.
        const lane=hash(['time',r.shift,native]);
        const topic=hash(['family',row.family]);
        const elementKinds=m.elements.map(e=>e.kind);
        const wire={id,lane,topic,group:r.group,channel:r.channel,at,groupName:m.group,
          sender:m.sender??'',senderId:String(m.sender_id||m.sender||'unknown'),text:body,
          pictures:files,document:r.file?m.attachment_description:null,elementKinds};
        messages.push(wire);
        channels[r.channel]++;
        const phase={key,id,at:m.at,sourceAt:at,offset:delta,channel:r.channel,proof:r.proof,
          images:files.length,file:!!r.file,web:/https?:\/\//i.test(body),reply:elementKinds.includes('reply')};
        row.steps.push(phase);
        masked.set(id,key);
      }
    }
    if(visible.has(s.id))catalog.push(row);
  }
  assert(inv.size===0 && catalog.filter(x=>x.role==='model').length===dev.size);
  for(const f of clock){
    const filtered=f.cards.filter(c=>visible.has(c.id));
    markers.push({at:f.at,cards:filtered.map(c=>({id:c.id,closed:!!c.closed,end:c.end??null}))});
  }
  // No case keys, approvals, judge notes, hidden groups or future clock markers in the extractor bundle.
  const payload={schema:1,settings:inventory.settings,profile:{college:aligned.profile.college,gender:aligned.profile.gender},
    messages:messages.sort((a,b)=>Date.parse(a.at)-Date.parse(b.at)||a.id.localeCompare(b.id)),material};
  const artifact={format:'arior.offline.v2',revision:sourceRevision,partition:version,
    original:frozen.version,feedback:digest(feedback),input:digest(payload),catalog,markers,mediaAudit,
    overview:{all:frozen.rows.length,model:dev.size+plan.holdout.length,development:dev.size,holdout:plan.holdout.length,
      ui:frozen.rows.filter(x=>x.role==='ui').length,allSteps:frozen.rows.filter(x=>x.role==='model').flatMap(x=>x.checks).length,
      allInputs:inventory.rows.length,images:allImages,docs:fileCount,devImages:shownImages,channels}};
  return {payload,artifact:{...artifact,version:digest(artifact)}};
}
