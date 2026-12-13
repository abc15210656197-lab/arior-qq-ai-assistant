import {readFileSync,writeFileSync,realpathSync,existsSync} from 'node:fs';
import {join,resolve} from 'node:path';
import assert from 'node:assert/strict';
import {unpack,freeze,digest} from './dataset.mjs';
import {partition} from './partition.mjs';

const [archive,directory,clock]=process.argv.slice(2);
const read=file=>JSON.parse(readFileSync(file,'utf8').replace(/^\uFEFF/,''));
for(const file of [archive,directory,clock])
  assert(file && /^D:\\/i.test(realpathSync(file)),'Use local paths on D:');
const manifest=read(join(directory,'题库清单.json'));
const {aligned}=unpack(archive);
const frozen=freeze(aligned);
const calibration=manifest.calibration.map(c=>c.id);
assert(manifest.dataset===frozen.version && manifest.version===digest([frozen.version,manifest.calibration.map(c=>c.fp)]),
  'Review page version mismatch');
const plan=partition(aligned.cases,calibration,read(clock),frozen.version);
const out=resolve(directory,'回放分组.json');
if(existsSync(out)){
  assert(/^D:\\/i.test(realpathSync(out)) && digest(read(out))===digest(plan),'Frozen partition has changed');
}else writeFileSync(out,JSON.stringify(plan,null,2),{flag:'wx'});
assert.equal(digest(read(out)),digest(plan));
console.log(JSON.stringify({calibration:calibration.length,development:plan.development.length,holdout:plan.holdout.length,
  originalImages:plan.requireImageReview.length,unknown:plan.requireChannelReview.length,
  clock:plan.clock.officialPackets.length,version:plan.version.slice(0,12)}));
