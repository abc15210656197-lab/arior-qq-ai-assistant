// Reads the local export as data. Never evaluate scripts or send an HTTP request.
import {readFileSync} from 'node:fs';
import {createHash} from 'node:crypto';
import assert from 'node:assert/strict';

export const digest = value => createHash('sha256')
  .update(typeof value === 'string' || Buffer.isBuffer(value) ? value : JSON.stringify(value)).digest('hex');
export const images = m => m.imageShas?.length ? m.imageShas : m.imageSha ? [m.imageSha] : [];
export function unpack(file) {
  const text = readFileSync(file, 'utf8');
  function data(key) {
    const tag = '<script id="'+key+'" type="application/json">';
    const start = text.indexOf(tag);
    const end = text.indexOf('</script>',start);
    assert(start>=0 && end>start && text.lastIndexOf(tag)===start,'Missing or duplicate data block '+key);
    return JSON.parse(text.slice(start+tag.length,end));
  }
  const {aligned,clock} = data('timelineData');
  const hist=data('hist'), scans=data('scans'), workshop=data('post').workshop;
  assert.equal(hist.length,aligned.cases.length);
  assert.equal(scans.length,hist.length);
  for (const [i,s] of aligned.cases.entries()) {
    assert(s.id===hist[i].id && scans[i]?.length,'Missing reference '+s.id);
    for (const shot of scans[i]) assert(/^data:image\/(?:png|jpeg|webp);base64,[a-z0-9+/=]+$/i.test(shot.src),'Invalid screenshot');
  }
  return {aligned,clock,hist,scans,workshop};
}

export function freeze(aligned) {
  const ids = new Set();
  for(const [key,value] of Object.entries(aligned.originals)){
    assert.equal(digest(Buffer.from(value,'base64')),key,'Invalid source picture');
  }
  const rows=aligned.cases.map(s=>{
    assert(/^A-\d{4}$/.test(s.id)&&!ids.has(s.id)&&['ui','model'].includes(s.role), 'Invalid ID or role');
    ids.add(s.id);
    const messages=s.input.batches.flatMap(b=>b.messages);
    const batchEnds=[];
    let offset=0, previous=-Infinity;
    for (const b of s.input.batches){
      const at=Date.parse(b.at);
      assert(at>=previous && b.messages.length, s.id+' invalid batch');
      previous=at;
      for (const m of b.messages){
        assert(Date.parse(m.at)<=at,s.id+' future message');
        for (const key of images(m)) assert(Object.hasOwn(aligned.originals,key),s.id+' missing image');
      }
      offset+=b.messages.length;
      batchEnds.push(offset);
    }
    const checks=s.checks.map((c,k)=>{
      assert(Number.isInteger(c.index) && c.index>0 && c.index<=messages.length && c.must?.trim() && c.avoid?.trim(),s.id+' invalid check');
      assert(!k||s.checks[k-1].index<=c.index,s.id+' out of order checks');
      return {key:s.id+'.'+(k+1),after:c.index,must:c.must,avoid:c.avoid};
    });
    assert(checks.length && checks[0].after===1,s.id+' no initial check');
    // A checkpoint is activated by a visible prefix. Never assume one card per message.
    const stages=batchEnds.map((end,b)=>{
      const start=batchEnds[b-1]??0;
      return {batch:b+1,at:s.input.batches[b].at,received:end,
        activated:checks.filter(c=>c.after>start&&c.after<=end).map(c=>c.key)};
    });
    const fingerprint=digest({namespace:'arior.local.v1',s,profile:aligned.profile});
    return {id:s.id,role:s.role,suite:s.suite,sharedWith:s.sharedWith,aliases:s.aliases,
      fingerprint,stages,checks};
  });
  for(const s of rows) if(s.sharedWith) assert(ids.has(s.sharedWith),'Unknown shared source');
  const version=digest(rows);
  return {format:'arior.local.v1',version,rows};
}

// Preserve every applicable checkpoint for reviewers. Dropping earlier checks is never implicit.
export function asOf(dataset,until) {
  assert(Number.isFinite(Date.parse(until)));
  const rows=dataset.rows.filter(s=>s.role==='model').map(s=>{
    const stages=s.stages.filter(b=>Date.parse(b.at)<=Date.parse(until));
    const visible=stages.at(-1)?.received??0;
    return {id:s.id,fingerprint:s.fingerprint,stages,checks:s.checks.filter(k=>k.after<=visible)};
  }).filter(s=>s.stages.length);
  return {format:dataset.format,version:dataset.version,until,rows};
}

// The model view never receives rubric keys, references, scenario titles, future sources, or judge notes.
export function evidenceAt(sample, originals, received) {
  const messages=sample.input.batches.flatMap(b=>b.messages);
  assert(Number.isInteger(received)&&received>=0&&received<=messages.length);
  const pictures={};
  const visible=messages.slice(0,received).map(m=>{
    const out={};
    for (const key of ['id','at','text','group','group_kind','sender','sender_id','reply_to','attachment_description','fileSha','imageSha','imageShas']){
      if(Object.hasOwn(m,key)) out[key]=m[key];
    }
    for (const hash of images(m)){
      assert(Object.hasOwn(originals,hash));
      pictures[hash]=originals[hash];
    }
    return out;
  });
  return {messages:visible,pictures};
}
