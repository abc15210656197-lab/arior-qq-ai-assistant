'use strict';
const $=id=>document.getElementById(id);
const D=JSON.parse($('data').textContent), list=D.cards;
const key='arior-review-v1-'+D.version, types=['good','bad','either'];
const escapeText=v=>String(v??'').replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;');
let marks={}, pos=0, showOld=false, drawing=false, drag, timer, dirty=false;
const current=()=>list[pos];
const count=()=>list.filter(c=>marks[c.id]?.vote).length;
function feedback(c=current()){
  return marks[c.id]??={vote:null,note:'',rings:[],picked:[],consulted:false};
}
function response() {
  return {format:'arior.feedback.v1',version:D.version,dataset:D.dataset,position:pos,completed:count(),
    answers:list.map(c=>({id:c.id,fp:c.fp,...feedback(c)}))};
}
function restore(saved){
  if(saved?.format!=='arior.feedback.v1'||saved.version!==D.version||saved.dataset!==D.dataset||
    !Array.isArray(saved.answers)||saved.answers.length!==list.length)throw Error('版本或题目数量不一致');
  const clean={};
  list.forEach((c,i)=>{
    const a=saved.answers[i];
    if(a.id!==c.id||a.fp!==c.fp||!types.concat(null).includes(a.vote)||typeof a.note!=='string'||a.note.length>800||
      !Array.isArray(a.rings)||a.rings.length>32||!Array.isArray(a.picked)||a.picked.length>6||
      a.picked.some(v=>!Number.isInteger(v)||v<0||v>=6||c.id!=='A-0044')||
      a.rings.some(r=>!Array.isArray(r)||r.length!==5||!Number.isInteger(r[0])||r[0]<0||
        r[0]>=c.focus.length+(c.id==='A-0044'?1:0)||!r.slice(1).every(v=>Number.isFinite(v)&&v>=0&&v<=1)))throw Error('标注数据不完整');
    clean[c.id]={vote:a.vote,note:a.note,rings:a.rings,picked:[...new Set(a.picked)],consulted:a.consulted===true};
  });
  marks=clean;
  pos=Number.isInteger(saved.position)&&list[saved.position]?saved.position:0;
}
function tell(s){
  clearTimeout(timer);$('toast').textContent=s;$('toast').hidden=false;
  timer=setTimeout(()=>$('toast').hidden=true,4200);
}
function autosave(){
  dirty=true;
  try{localStorage.setItem(key,JSON.stringify(response()));$('saved').textContent='已记在此浏览器';dirty=false}
  catch{$('saved').textContent='请保存反馈文件';}
}
try{const raw=localStorage.getItem(key); if(raw){restore(JSON.parse(raw));$('saved').textContent='已恢复进度'}}
catch{tell('未能恢复本机记录，可导入之前保存的反馈。')}
window.addEventListener('beforeunload',e=>{if(dirty){e.preventDefault();e.returnValue=true}});
const pct=(x,b)=>100*x/b+'%';
function plate(o,k,flags={}){
  const {w,h}=o;
  const crop=o.crop?'width:'+pct(o.crop[2],w)+';height:auto;left:-'+pct(o.crop[0],w)+';top:-'+pct(o.crop[1],h):'';
  const special=!!flags.slots;
  const box=([x,y,dx,dy],old)=>'<ellipse '+(old?'class="old"':'')+' cx="'+(x+dx/2)+'" cy="'+(y+dy/2)+'" rx="'+dx/2+'" ry="'+dy/2+'"/>';
  const red=(flags.old||showOld?o.rings??[]:[]).map(r=>box(r,true)).join('');
  const mine=flags.old?'':feedback().rings.filter(a=>a[0]===k).map(([,x,y,dx,dy])=>box([x*w,y*h,dx*w,dy*h])).join('');
  const action=special?o.boxes.map((b,i)=>{
    const on=feedback().picked.includes(i);
    const style='left:'+pct(b.x,w)+';top:'+pct(b.y,h)+';width:'+pct(b.w,w)+';height:'+pct(b.h,h);
    const cut='inset('+pct(b.y-1,h)+' '+pct(w-b.x-b.w-1,w)+' '+pct(h-b.y-b.h-1,h)+' '+pct(b.x-1,w)+')';
    return (on?'<img src="data:image/png;base64,'+D.workshop.selected.png+'" alt="" style="clip-path:'+cut+'">':'')+
      '<button data-session="'+i+'" aria-pressed="'+on+'" aria-label="'+escapeText(b.title+(on?' 移出模拟周历':' 加入模拟周历'))+'" style="'+style+'"></button>';
  }).join(''):'';
  const name=flags.old?'对照截图':special?'报名后场次卡':'第 '+(k+1)+' 张卡片';
  return '<div class="shot" '+(flags.old?'':'data-key="'+k+'"')+' style="--max:'+Math.round(Math.max(520,w))+'px;--ratio:'+w+'/'+h+'" tabindex="0" aria-label="'+name+'，点击放大"><img alt="'+name+'" draggable="false" src="'+(special?'data:image/png;base64,'+o.png:o.src)+'" style="'+crop+'">'+action+'<svg aria-hidden="true" viewBox="0 0 '+w+' '+h+'">'+red+mine+'</svg></div>';
}
function photos(){
  const c=current(),a=feedback();
  $('photos').innerHTML=c.focus.map((o,i)=>plate(o,i)).join('')+
    (c.id==='A-0044'?'<div class="sub">点「我要报名」后<small>已试选 '+a.picked.length+' / 6 场</small></div>'+plate(D.workshop.empty,c.focus.length,{slots:true}):'');
  $('undo').hidden=!a.rings.length;
  $('mark').setAttribute('aria-pressed',String(drawing));
  $('mark').textContent=drawing?'结束圈选':'圈出问题';
  $('photos').classList.toggle('drawing',drawing);
  $('tip').classList.toggle('active',drawing);
  $('tip').textContent=drawing?'在卡片上按住拖动，松开画红圈。按 Esc 结束圈选。':
    (c.id==='A-0044'?'下方六场可独立试选，不会写入真实周历。':c.id==='A-0046'?'请一起看上面的作业卡和下面的日程卡。':'点击卡片可放大。')+
    (a.rings.length?' 已圈选 '+a.rings.length+' 处。':'');
}
function controls(){
  const a=feedback(),n=count();
  $('nav').innerHTML=list.map((c,i)=>'<button data-index="'+i+'" aria-label="第 '+(i+1)+' 组'+(feedback(c).vote?'，已判断':'')+'" aria-current="'+(i===pos)+'" '+(feedback(c).vote?'data-answered':'')+'>'+String(i+1).padStart(2,'0')+'</button>').join('');
  $('total').textContent='已判断 '+n+' / '+list.length+' 组';
  document.querySelectorAll('[data-vote]').forEach(b=>b.setAttribute('aria-pressed',String(b.dataset.vote===a.vote)));
  $('consult').hidden=!a.vote;
  $('consult').textContent=showOld?'收起旧标注':'看旧标注';
  $('back').disabled=pos===0;
  $('next').textContent=n===list.length?'完成并保存':pos===list.length-1?'查看未判断':'下一组 →';
  $('status').textContent=n===list.length?'全部完成，保存后可交回反馈文件。':
    a.vote==='bad'?'有问题的地方可以圈出来，或写一句原因。':
    a.vote==='either'?'保留你的偏好，不强制统一这种写法。':
    a.vote==='good'?'可以补充最想保留的细节。':'可用左右方向键切换';
}
function paint(scroll=false){
  const c=current();
  $('id').textContent=c.id;
  $('origin').textContent=c.origin;
  $('note').value=feedback().note;
  $('reference').hidden=!showOld;
  $('reference').innerHTML=showOld?'<b>旧标注 · 仅供对照</b><p>'+escapeText(c.note)+'</p><div class="refshots">'+c.prior.map((x,k)=>plate(x,k,{old:true})).join('')+'</div>':'';
  photos();controls();
  if(scroll)window.scrollTo(0,0);
}
function go(i){if(!list[i])return;pos=i;showOld=drawing=false;drag=null;paint(true);autosave()}
function vote(value){
  const a=feedback();a.vote=a.vote===value?null:value;
  if(!a.vote||showOld){showOld=false;paint()}else controls();
  autosave();
}
function dialog(title,html,zoom=false){
  $('modal').classList.toggle('zoom',zoom);$('modalTitle').textContent=title;
  $('modalBody').innerHTML=html;$('modal').showModal();$('modal').scrollTop=0;
}
$('proof').onclick=()=>{
  const c=current();
  const contents=c.messages.map((m,i)=>{
    const pics=m.images.map(key=>{
      const raw=c.pictures[key];
      const type=raw.startsWith('/9j')?'jpeg':raw.startsWith('UklG')?'webp':raw.startsWith('R0lG')?'gif':'png';
      return '<img alt="原消息配图" loading="lazy" src="data:image/'+type+';base64,'+raw+'">';
    });
    return '<article><b>第 '+(i+1)+' 条　'+escapeText(m.at.slice(0,19).replace('T',' '))+'</b><p>'+escapeText(m.text)+'</p>'+pics.join('')+(m.file?'<p>附件摘录　'+escapeText(m.file)+'</p>':'')+'</article>';
  });
  dialog('本机消息依据','<p class="muted">这里按测试时间排列。消息日期已平移，图片和原卡保留当时日期。请忽略这种日期差异。</p>'+contents.join(''));
};
$('close').onclick=()=>$('modal').close();
$('modal').onclick=e=>{if(e.target.closest('.shot'))$('modal').close()};
$('modal').onclose=()=>$('modalBody').replaceChildren();
$('mark').onclick=()=>{drawing=!drawing;photos()};
$('undo').onclick=()=>{feedback().rings.pop();photos();autosave()};
$('consult').onclick=()=>{if(!feedback().vote)return;showOld=!showOld;feedback().consulted=true;paint();autosave()};
$('note').oninput=()=>{feedback().note=$('note').value;autosave()};
$('back').onclick=()=>go(pos-1);
$('next').onclick=()=>{
  if(count()===list.length){save();return}
  go(pos+1<list.length?pos+1:list.findIndex(c=>!feedback(c).vote));
};
function point(e,el){
  const b=el.getBoundingClientRect(),clamp=v=>Math.min(1,Math.max(0,v));
  return [clamp((e.clientX-b.left)/b.width),clamp((e.clientY-b.top)/b.height)];
}
$('photos').onpointerdown=e=>{
  const box=e.target.closest('.shot[data-key]');
  if(!drawing||!box||!e.isPrimary||e.button!==0)return;
  e.preventDefault();
  const hint=document.createElementNS('http://www.w3.org/2000/svg','ellipse');
  box.querySelector('svg').append(hint);box.setPointerCapture(e.pointerId);
  drag={box,hint,pt:point(e,box),pointer:e.pointerId};
};
$('photos').onpointermove=e=>{
  if(!drag||e.pointerId!==drag.pointer)return;
  const {box,hint,pt:[x,y]}=drag,[a,b]=point(e,box);
  const {width:w,height:h}=box.querySelector('svg').viewBox.baseVal;
  const xy={cx:(a+x)*w/2,cy:(b+y)*h/2,rx:Math.abs(a-x)*w/2,ry:Math.abs(b-y)*h/2};
  for(const [k,v] of Object.entries(xy))hint.setAttribute(k,v);
};
$('photos').onpointerup=e=>{
  if(!drag||e.pointerId!==drag.pointer)return;
  const {box,pt:[x,y]}=drag,[a,b]=point(e,box);drag=null;
  const dx=Math.abs(x-a),dy=Math.abs(y-b);
  if(feedback().rings.length>=32)tell('本组已有 32 个圈，请先撤销或补充文字。');
  else if(dx*box.clientWidth>5&&dy*box.clientHeight>5){
    feedback().rings.push([+box.dataset.key,Math.min(a,x),Math.min(b,y),dx,dy]);autosave();
  }
  photos();
};
$('photos').onpointercancel=()=>{drag=null;photos()};
document.addEventListener('click',e=>{
  const b=e.target.closest('button'),el=e.target.closest('.shot');
  if($('modal').open||e.target.closest('dialog'))return;
  if(b){
    const d=b.dataset;
    if('index' in d)go(+d.index);
    else if(d.vote)vote(d.vote);
    else if('session' in d&&!drawing){
      const a=feedback(),i=+d.session;
      a.picked=a.picked.includes(i)?a.picked.filter(k=>k!==i):a.picked.concat(i);
      photos();autosave();
    }
  }else if(el&&(!drawing||!el.hasAttribute('data-key')))dialog('放大查看 · '+current().id,el.outerHTML,true);
});
document.addEventListener('keydown',e=>{
  if($('modal').open||e.ctrlKey||e.altKey||e.metaKey||e.target.closest('textarea,input'))return;
  if(e.key==='ArrowRight')go(pos+1);
  if(e.key==='ArrowLeft')go(pos-1);
  if(['1','2','3'].includes(e.key)&&!e.repeat)vote(types[+e.key-1]);
  if(e.key==='Escape'){drawing=false;drag=null;photos()}
  if(e.key==='Enter'&&e.target.matches('.shot'))e.target.click();
});
async function save(){
  const body=JSON.stringify(response(),null,2);
  const name='Arior-反馈-'+D.version.slice(0,8)+'.json';
  try{
    if(window.showSaveFilePicker){
      const file=await window.showSaveFilePicker({suggestedName:name,types:[{description:'反馈记录',accept:{'application/json':['.json']}}]});
      const stream=await file.createWritable();await stream.write(body);await stream.close();
      if(body!==await (await file.getFile()).text())throw Error('readback');
      dirty=body!==JSON.stringify(response(),null,2);tell('已保存反馈。只需交回这个 JSON 文件。');return;
    }
  }catch(e){if(e.name==='AbortError')return;if(e.name!=='SecurityError'){tell('保存未完成，请重试。');return}}
  const link=document.createElement('a');link.href=URL.createObjectURL(new Blob([body],{type:'application/json'}));
  link.download=name;link.click();setTimeout(()=>URL.revokeObjectURL(link.href),3000);
  tell('已请求下载，请确认 JSON 文件已保存。');
}
$('save').onclick=save;
$('import').onclick=()=>$('file').click();
$('file').onchange=async e=>{
  const file=e.target.files[0];if(!file)return;e.target.value='';
  try{
    if(file.size>512000)throw Error();
    const obj=JSON.parse(await file.text());
    if((count()||list.some(c=>feedback(c).note||feedback(c).rings.length))&&!confirm('用所选文件替换当前浏览器的判断和备注？'))return;
    restore(obj);showOld=drawing=false;paint(true);autosave();tell('已恢复 '+count()+' 组判断。');
  }catch{tell('这份反馈与本页不匹配，原有判断已保留。')}
};
paint();