import test from 'node:test';
import assert from 'node:assert/strict';
import {collectRatings,adjudicate} from './feedback.mjs';

function rating(){
  const manifest={dataset:'dataset',version:'v1',calibration:[
    {id:'A-0044',fp:'x',role:'ui'},{id:'A-0054',fp:'y',role:'model'}]};
  const answers=manifest.calibration.map(({id,fp},i)=>({id,fp,vote:i?null:'either',note:'local text',
    rings:[[0,0.1,0.2,0.5,0.6]],consulted:!i,picked:i?[]:[0,3]}));
  return [manifest,{format:'arior.feedback.v1',dataset:'dataset',version:'v1',completed:1,answers}];
}

test('partial feedback preserves the human verdict but strips private content and trial clicks',()=>{
  const r=collectRatings(...rating());
  assert.deepEqual(r.pending,['A-0054']);
  assert.equal(r.completed,1);
  assert.deepEqual(r.rows[0],{id:'A-0044',fp:'x',role:'ui',vote:'either',consulted:true,annotations:1,noted:true});
  assert(!JSON.stringify(r).includes('local text'));
});

test('no substitution of the dataset, vote, order, evidence or count',()=>{
  for(const corrupt of [a=>a.dataset='other',a=>a.version='v2',a=>a.answers[0].fp='rev',
      a=>a.answers.reverse(),a=>a.answers.pop(),a=>a.answers[0].vote='yes',a=>a.completed=2,
      a=>a.answers[0].rings[0][2]=1.1,a=>a.answers[1].picked=[0],a=>a.answers[0].picked=[6]]){
    const [m,a]=rating();
    corrupt(a);
    assert.throws(()=>collectRatings(m,a));
  }
});

function request(){
  const keys=['one','two'];
  const outputs=keys.map(key=>({key,processed:true,hardChecks:'pass',evidenceIds:[key+'-a',key+'-b']}));
  const judges=['a','b'].map(reviewer=>({reviewer,fingerprint:'f',blindFindings:[],decisions:keys.map(key=>({
    key,evidenceId:key+'-'+reviewer,vote:'pass'
  }))}));
  return {keys,outputs,judges,fingerprint:'f'};
}

test('match by checkpoint rather than position and keep the failing checkpoint',()=>{
  const x=request();
  x.judges[1].decisions.reverse();
  assert.equal(adjudicate(x).status,'pass');
  x.judges[0].decisions[0].vote='fail';
  assert.equal(adjudicate(x).status,'disputed');
  x.judges[1].decisions[1].vote='fail';
  assert.deepEqual(adjudicate(x),{status:'fail',rows:[{key:'one',status:'fail'},{key:'two',status:'pass'}]});
});

test('incomplete extraction, missing evidence and hard failures cannot be approved by agreement',()=>{
  for(const corrupt of [x=>x.outputs[0].processed=false,x=>delete x.outputs[0].hardChecks,
    x=>x.outputs[0].evidenceIds=[],x=>x.judges[0].decisions[0].evidenceId='two-a',
    x=>x.judges[0].decisions[0].vote='insufficient']){
    const x=request();
    corrupt(x);
    assert.equal(adjudicate(x).status,'insufficient');
  }
  const x=request();
  x.outputs[1].hardChecks='fail';
  assert.equal(adjudicate(x).status,'fail');
});

test('require two distinct reviews, same revision and exact checkpoint coverage',()=>{
  for(const corrupt of [x=>x.judges.pop(),x=>x.judges[0].reviewer='b',x=>x.judges[1].fingerprint='v2',
    x=>delete x.judges[0].blindFindings,x=>x.outputs[0].key='two',x=>x.outputs.pop(),
    x=>x.judges[1].decisions[0].key='two',x=>x.judges[1].decisions.pop(),x=>x.judges[1].decisions[0]=null]){
    const x=request();
    corrupt(x);
    assert.equal(adjudicate(x).status,'insufficient');
  }
  assert.throws(()=>adjudicate({...request(),keys:[]}));
  assert.throws(()=>adjudicate({...request(),keys:['one','one']}));
});
