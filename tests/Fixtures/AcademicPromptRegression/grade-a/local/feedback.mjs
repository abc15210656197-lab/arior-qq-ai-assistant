import assert from 'node:assert/strict';

// A vote is for the visible card only. It does not certify the historical steps,
// exact wording or timestamps, and trial clicks are not registration decisions.
export function collectRatings(manifest, data) {
  assert(data?.format==='arior.feedback.v1' && data.version===manifest.version &&
    data.dataset===manifest.dataset,'Unrecognized feedback version');
  assert(Array.isArray(data.answers)&&data.answers.length===manifest.calibration.length,'Incomplete inventory');
  assert(manifest.calibration.length>0 && new Set(manifest.calibration.map(c=>c.id)).size===manifest.calibration.length,
    'Invalid calibration manifest');
  const rows=manifest.calibration.map((c,i)=>{
    const a=data.answers[i];
    assert(a.id===c.id && a.fp===c.fp && ['good','bad','either',null].includes(a.vote),'Incorrect card or rating');
    assert(typeof a.note==='string' && a.note.length<=800 && Array.isArray(a.rings) && a.rings.length<=32 &&
      a.rings.every(x=>Array.isArray(x) && x.length===5 && Number.isInteger(x[0]) && x[0]>=0 &&
        x.slice(1).every(v=>Number.isFinite(v)&&v>=0&&v<=1)), 'Invalid annotations');
    assert(Array.isArray(a.picked) && new Set(a.picked).size===a.picked.length &&
      a.picked.every(x=>c.id==='A-0044' && Number.isInteger(x) && x>=0 && x<6) &&
      typeof a.consulted==='boolean','Invalid trial or consultation');
    return {id:c.id,fp:c.fp,vote:a.vote,role:c.role,consulted:a.consulted===true,
      annotations:a.rings.length,noted:!!a.note.trim()};
  });
  const completed=rows.filter(r=>r.vote!==null).length;
  assert(completed===data.completed,'Completion mismatch');
  return {completed,pending:rows.filter(r=>!r.vote).map(r=>r.id),rows};
}

// Format and coverage checks only. Distinct identities cannot prove independent
// inference. The coordinator must isolate both reviews and withhold future outputs.
export function adjudicate({keys,outputs,judges,fingerprint}) {
  const valid=x=>typeof x==='string' && x.length>0 && x.trim()===x;
  assert(Array.isArray(keys)&&new Set(keys).size===keys.length&&keys.length>0&&keys.every(valid),
    'Expected an independent checklist');
  if (!Array.isArray(judges)||judges.length!==2||judges[0]?.reviewer===judges[1]?.reviewer||
      !valid(fingerprint)||judges.some(j=>!valid(j?.reviewer)||j.fingerprint!==fingerprint||!Array.isArray(j.decisions)||
        !Array.isArray(j.blindFindings))) return {status:'insufficient',reason:'reviewers'};
  const covers=xs=>Array.isArray(xs)&&xs.length===keys.length&&xs.every(x=>keys.includes(x?.key))&&
    new Set(xs.map(x=>x.key)).size===keys.length;
  if (!covers(outputs)||judges.some(j=>!covers(j.decisions))) return {status:'insufficient',reason:'coverage'};
  const rows=outputs.map(o=>{
    const result=status=>({key:o.key,status});
    if(o.hardChecks==='fail') return result('fail');
    if(o.hardChecks!=='pass'||o.processed!==true||!Array.isArray(o.evidenceIds)||
        !o.evidenceIds.length||!o.evidenceIds.every(valid)) return result('insufficient');
    const vs=judges.map(j=>j.decisions.find(d=>d.key===o.key));
    if(vs.some(d=>!['pass','fail'].includes(d.vote)||!o.evidenceIds.includes(d.evidenceId)))
      return result('insufficient');
    return result(vs[0].vote===vs[1].vote?vs[0].vote:'disputed');
  });
  const status=['fail','disputed','insufficient'].find(s=>rows.some(r=>r.status===s))||'pass';
  return {status,rows};
}
