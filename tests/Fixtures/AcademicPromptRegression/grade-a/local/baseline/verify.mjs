import {join} from 'node:path';
import {readFileSync} from 'node:fs';
import assert from 'node:assert/strict';
import {digest} from '../dataset.mjs';
import {ledger} from './ledger.mjs';
import {open,judgeKey,inputKey,drive,read} from './prepare.mjs';

function inspect(directory){
  const file=name=>drive(join(directory,name));
  const frozen=read(file('inventory.json'));
  const criteria=open(file('criteria.local'),judgeKey);
  const inputs=open(file('inputs.local'),inputKey);
  const report=read(file('offline-runs.json'));
  const result=read(file('baseline.json'));
  assert(digest(inputs)===criteria.input && frozen.input===criteria.input && frozen.version===criteria.version &&
         frozen.feedback===criteria.feedback && frozen.partition===criteria.partition,'Invalid baseline inputs or key');
  assert(digest(readFileSync(file('回放与基线.html')))===result.checksums.html,'Page changed');
  assert(digest(readFileSync(file('offline-runs.json')))===result.checksums.runs,'Capture changed');
  const repeat=ledger(criteria,report);
  for(const [key,value] of Object.entries(repeat))assert(digest(value)===digest(result[key]),'Checkpoint binding changed');
  const steps=criteria.catalog.flatMap(c=>c.steps);
  const rows=new Map(inputs.messages.map(m=>[m.id,m]));
  assert(rows.size===steps.length&&steps.every(x=>rows.has(x.id)),'Input membership mismatch');
  assert(!Object.keys(inputs).some(k=>!['schema','settings','profile','messages','material'].includes(k)));
  assert(result.trials.every(r=>r.checks.every(k=>k.score===null && k.state==='not-run')),'Offline scores must be empty');
  const counts=result.packets.flatMap(p=>p.steps).length;
  assert(counts===steps.length && result.staticFrames===result.boundaries.length*3+3);
  const shadows=report.runs[0].prefixes;
  return {input:criteria.input,feedback:criteria.feedback,partition:criteria.partition,
    requests:report.runs[0].fingerprint,steps:digest(result.rows),clocks:digest(result.boundaries),
    counts:{rounds:result.trials.length,requestsPerRound:result.packets.length,receiptsPerRound:counts,
      prefixWindows:shadows.length,prefixRequests:shadows.flatMap(t=>t.requests).length,
      modelCalls:result.modelCalls,scored:report.scored,checks:result.totals.checks}};
}
const [target,other]=process.argv.slice(2);
const first=inspect(target);
if(other){
  const second=inspect(other);
  for(const key of Object.keys(first))assert(digest(first[key])===digest(second[key]),'Changed comparison component '+key);
}
console.log(JSON.stringify({verified:true,compared:!!other,...first.counts,requestHash:first.requests.slice(0,12)}));
