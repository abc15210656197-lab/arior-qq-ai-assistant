import test from 'node:test';
import assert from 'node:assert/strict';
import {digest,freeze,evidenceAt,asOf} from './dataset.mjs';

function example() {
  const bytes = Buffer.from('example');
  const hash=digest(bytes);
  const first='2031-05-01T12:00:00+08:00', next='2031-05-01T12:00:30+08:00';
  const input={batches:[
    {at:first,messages:[{at:first,text:'initial',sender_id:'x',dateNote:'review only',must:'not an input'}]},
    {at:next,messages:[{at:next,text:'change',imageSha:hash,imageDayOffset:7}]}
  ]};
  const checks=[{index:1,must:'old',avoid:'future'},{index:2,must:'changed',avoid:'duplicate'}];
  return {originals:{[hash]:bytes.toString('base64')},cases:[
    {id:'A-0998',input,checks,role:'model'},
    {id:'A-0999',input,checks,role:'ui',sharedWith:'A-0998'}
  ]};
}

test('cumulative judge records omit future stages and exclude UI-only copies',()=>{
  const d=example(), m=freeze(d);
  const end=asOf(m,d.cases[0].input.batches[1].at);
  assert.equal(end.rows.length,1);
  assert.equal(end.rows[0].checks.length,2);
  assert.deepEqual(end.rows[0].stages.map(s=>s.activated),[['A-0998.1'],['A-0998.2']]);
  assert.equal(asOf(m,'2031-05-01T04:00:29Z').rows[0].checks.length,1);
  assert.equal(asOf(m,'2031-05-01T03:59:59Z').rows.length,0);
});

test('a model prefix has no later image, synthetic date hint, or expected values',()=>{
  const d=example(), c=d.cases[0];
  const before=evidenceAt(c,d.originals,1);
  assert.deepEqual(Object.keys(before.pictures),[]);
  assert.deepEqual(Object.keys(before.messages[0]).sort(),['at','sender_id','text']);
  const after=evidenceAt(c,d.originals,2);
  assert.equal(Object.keys(after.pictures).length,1);
  assert(!('imageDayOffset' in after.messages[1]));
  assert.throws(()=>evidenceAt(c,d.originals,3));
});

test('changing one checkpoint invalidates the old fingerprint',()=>{
  const d=example(),version=freeze(d).version;
  d.cases[0].checks[1].avoid='new';
  assert.notEqual(version,freeze(d).version);
});

test('broken files, duplicate ids and contradictory timelines are rejected',()=>{
  for (const mutate of [
    d=>{d.cases[1].id=d.cases[0].id},
    d=>{d.cases[0].checks[0].index=3},
    d=>{d.originals={}},
    d=>{d.originals[Object.keys(d.originals)[0]]='eA=='},
    d=>{d.cases[0].input.batches[0].messages[0].at='2032-01-02T00:00:00Z'}
  ]) {
    const d=example(); mutate(d); assert.throws(()=>freeze(d));
  }
});
