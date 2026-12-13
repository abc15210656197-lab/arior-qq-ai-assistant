import {strict as assert} from 'node:assert';
import test from 'node:test';
import {partition} from './partition.mjs';

function data(){
  const cases=Array.from({length:16},(_,i)=>({
    id:'A-'+String(9000+i),kind:i<2?'none':i%2?'task':'event',role:i===15?'ui':'model',suite:'core',
    input:{batches:[{messages:[{id:'1',group:'example',at:String(i),text:'private '+i}]}]}
  }));
  cases[15].sharedWith=cases[4].id;
  cases[4].aliases=[cases[5].id];
  const msg=i=>cases[i].input.batches[0].messages[0];
  msg(5).fileSha=msg(6).imageSha='shared';
  msg(7).text='Same long piece of text 2031-02-03';
  msg(8).text='Same long piece of text 2032-06-08';
  const keys=cases.slice(0,-1).map(c=>c.id+'/1');
  const packets=keys.slice(0,14).map(k=>({Steps:[k]}));
  packets[6].Steps.push(...packets.splice(7,1)[0].Steps);
  const schedule={Mode:'metadata-only',ArrivalBasis:'published-time-proxy',Official:14,
    Batches:packets,Excluded:[{Key:keys[14],Channel:'unknown'}]};
  return [cases,[cases[15].id],schedule,'d1'];
}

test('hold out connected sources together, never a calibration copy or an unclassified source',()=>{
  const d=data();
  const p=partition(...d);
  assert.deepEqual(p,partition(...data()));
  assert.equal(p.holdout.length,3);
  assert.equal(p.development.length,12);
  assert.equal(new Set([...p.development,...p.holdout]).size,15);
  assert(p.linkedGroups.some(x=>x.length===6&&x.includes('A-9015')&&x.includes('A-9008')));
  for(const i of [4,5,6,7,8,14])assert(p.development.includes(d[0][i].id));
  assert.deepEqual(p.requireImageReview,['A-9006']);
  assert.deepEqual(p.requireChannelReview,['A-9014']);
  assert.equal(p.holdout.filter(id=>['A-9000','A-9001'].includes(id)).length,1);
  assert(!JSON.stringify(p).includes('private'));
});

test('matching local message IDs alone cannot collapse the cases, and changing evidence changes the plan',()=>{
  const d=data(), p=partition(...d);
  const held=d[0].find(c=>c.id===p.holdout[0]);
  held.input.batches[0].messages[0].fileSha='shared';
  assert(!partition(...d).holdout.includes(held.id));
  assert.notEqual(partition(...d).version,p.version);
});

test('reject duplicate or missing receipts, fabricated cohorts and non-isolated inventories',()=>{
  for(const change of [
    a=>a[2].Batches.pop(),a=>a[2].Batches.push(a[2].Batches[0]),a=>a[2].Official++,
    a=>a[2].Excluded[0].Channel='other',a=>a[1].push('unknown'),a=>a[1]=a[0].map(c=>c.id)
  ]){
    const args=data();
    change(args);
    assert.throws(()=>partition(...args));
  }
});
