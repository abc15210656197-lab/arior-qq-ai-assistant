'use strict';
const $=k=>document.getElementById(k), D=JSON.parse($('payload').textContent);
const esc=v=>String(v??'').replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;');
const dt=v=>v.slice(5,19).replace('T',' ');
const selected=new Set(), W='A-0044';
const percent=(x,y)=>100*x/y+'%';
const buttons=(list,key,on)=>list.map(([id,title])=>'<button data-'+key+'="'+id+'" aria-pressed="'+(id===on)+'">'+title+'</button>').join('');
const img=o=>'data:image/png;base64,'+o.png;
const checked=D.rows.filter(x=>x.assessment);
const cnt=D.overview,totals=D.totals;
const compare={before:'截止前 1 秒',exact:'截止当秒',after:'截止后 1 秒',running:'末场进行中',finished:'活动结束'};
let stage='before',showSlots=true,filter='model';
$('summary').textContent='每轮 '+(cnt.channels.official+cnt.channels.community)+' 条消息 · '+(totals.official+totals.community)+' 批整理请求 · '+cnt.holdout+' 道验收题隔离保留。尚无模型成绩。';
$('hash').textContent='输入校验 '+D.signature;
function plate(o,special=false){
  const width=o.w,height=o.h;
  let highlights='',areas='';
  if(special){
    for(const [i,b] of o.boxes.entries()){
      const on=selected.has(i);
      const c=D.choices.selected.boxes[i],x=Math.min(b.x,c.x)-1,y=Math.min(b.y,c.y)-1;
      const right=Math.max(b.x+b.w,c.x+c.w)+1,bottom=Math.max(b.y+b.h,c.y+c.h)+1;
      const inset=[percent(y,height),percent(width-right,width),percent(height-bottom,height),percent(x,width)].join(' ');
      if(on)highlights+='<img alt="" src="'+img(D.choices.selected)+'" style="clip-path:inset('+inset+')">';
      areas+='<button data-slot="'+i+'" aria-pressed="'+on+'" aria-label="'+esc(b.title)+(on?'，移出周历':'，加入周历')+'" style="top:'+percent(y,height)+';left:'+percent(x,width)+';width:'+percent(right-x,width)+';height:'+percent(bottom-y,height)+'"></button>';
    }
  }
  const name=special?'选场卡':o.id+' '+compare[o.phase];
  return '<div class="shot" role="group" tabindex="0" aria-label="'+esc(name)+'，点击放大" style="--ratio:'+width+'/'+height+'"><img alt="'+esc(name)+'" src="'+img(o)+'">'+highlights+areas+'</div>';
}
function paintClock(){
  const active=Object.keys(compare).indexOf(stage);
  $('stops').innerHTML=buttons(Object.entries(compare),'phase',stage);
  $('moment').textContent=active<3?'同时查看 5 项报名':'AI 工作坊 · '+(active===3?'末场结束前 1 秒':'末场结束时');
  $('timing').textContent=active<3?'按各自截止时刻对齐 · 点击卡片可放大':active===3?'05-11 14:59:59':'05-11 15:00:00 · 结束态为测试预览';
  const frames=D.images.filter(x=>x.phase===stage).sort((a,b)=>Number(b.id===W)-Number(a.id===W));
  $('cards').innerHTML=frames.map(f=>{
    const workshop=f.id===W;
    const slot=workshop&&active<3;
    const title=workshop?'AI 工作坊':D.rows.find(r=>r.id===f.id).title;
    const toggle=slot?'<button class="toggle" aria-pressed="'+showSlots+'" id="toggle">'+
      (showSlots?'收起场次':active===2?'点「报上了」后':'点「我要报名」后')+'</button>':'';
    return '<article class="sample"><div class="sampleHead"><b><span class="id">'+f.id+'</span>'+esc(title)+'</b><small>'+dt(f.at)+'　'+toggle+'</small></div>'+
      plate(f)+(slot&&showSlots?'<div class="sampleHead"><small>点「'+(active===2?'报上了':'我要报名')+'」后 · 可试选六场</small><span class="tally">已选 '+selected.size+' / 6</span></div>'+plate(D.choices.empty,true):'')+'</article>';
  }).join('');
}
function describe(r){
  const meta=[r.sources+' 条输入',r.role==='ui'?'仅界面':r.packets.length+' 批请求',
    r.native?'原时钟读取图片及关联消息':'',r.web?'网页未联网':'',r.reply?'含回复标记':''].filter(Boolean).join(' · ');
  const notes={
    'A-0023':'这次反馈涉及历史卡片样式，旧截图经过裁剪。改期规则沿用先前指导。',
    'A-0034':'这次反馈涉及群号遮挡。历史截图的遮挡不计入整理错误，未读状态按先前指导检查。',
    'A-0014':'本次没有补充原因。以下是原有的适用对象检查。',
    'A-0025':'本次没有补充原因。以下是原有的时间与地点检查。'};
  const remark=r.assessment==='bad'?(notes[r.id]||'请结合历史指导核对。'):
    r.assessment==='good'?'满意只针对本次看到的卡片，保留该行为。':'';
  return '<p>'+meta+'</p>'+(remark?'<p>'+remark+'</p>':'')+
    r.checks.map(c=>'<div class="stage"><small>第 '+c.n+' 条后　'+
      (c.mode==='prefix'?'单独回放 '+c.probe:c.mode==='ui'?'界面检查':'正常分批')+'</small><p>'+esc(c.must)+'</p><p class="avoid">'+esc(c.avoid)+'</p></div>').join('')+
    (r.observations.length?'<p class="description">可观察时刻　'+r.observations.map(x=>dt(x.at)+'（'+x.received+' 条）').join('　')+'</p>':'');
}
function detail(r,vote=false){
  const special=r.checks.some(x=>x.mode==='prefix');
  const verdict=vote?({bad:'有问题',good:'满意',either:'都可以'})[r.assessment]:
    r.role==='ui'?'界面':special?'含单独回放':'正常分批';
  const type=vote?r.assessment==='bad'?'amber':'':special?'amber':'neutral';
  return '<details class="case" data-id="'+r.id+'"><summary><span class="id">'+r.id+'</span><span class="name">'+esc(r.title)+'</span><small>'+
    r.checks.length+' 个检查点</small><span class="pill '+type+'">'+verdict+'</span></summary><div class="body">'+describe(r)+'</div></details>';
}
function paintList(){
 const model=D.rows.filter(x=>x.role==='model'),ui=D.rows.filter(x=>x.role==='ui');
 const split=model.filter(x=>x.checks.some(k=>k.mode==='prefix'));
 const types={model,split,ui};
 $('filters').innerHTML=buttons([['model','整理题 '+model.length],['split','含单独回放 '+split.length],['ui','界面题 '+ui.length]],'filter',filter);
 $('list').innerHTML=types[filter].map(x=>detail(x)).join('');
}
$('my').textContent='已核对 '+checked.length+' 组，满意 '+checked.filter(x=>x.assessment==='good').length+' 组，有问题 '+checked.filter(x=>x.assessment==='bad').length+' 组。点击查看判据。';
$('votes').innerHTML=checked.sort((a,b)=>Number(b.assessment==='bad')-Number(a.assessment==='bad')).map(x=>detail(x,true)).join('');
$('stats').innerHTML=[[totals.official,'通知群批次'],[totals.community,'交流群批次'],[totals.natural,'正常分批检查点'],[totals.diagnostic,'单独回放检查点']].map(([v,k])=>'<div><strong>'+v+'</strong><small>'+k+'</small></div>').join('');
function tab(k){
  for(const btn of document.querySelectorAll('[data-tab]')){
    const active=btn.dataset.tab===k;
    btn.setAttribute('aria-pressed',String(active));$(btn.dataset.tab).hidden=!active;
  }
}
document.addEventListener('click',e=>{
  const t=e.target, b=t.closest('button'), d=b?.dataset??{};
  if(d.tab)tab(d.tab);
  else if(d.phase){stage=d.phase;selected.clear();showSlots=true;paintClock();document.querySelector('[data-phase="'+stage+'"]').focus({preventScroll:true})}
  else if(d.filter){filter=d.filter;paintList()}
  else if(b?.id==='toggle'){showSlots=!showSlots;paintClock()}
  else if(d.slot!==undefined){
    const i=Number(d.slot);if(selected.has(i))selected.delete(i);else selected.add(i);
    paintClock();document.querySelector('[data-slot="'+i+'"]').focus({preventScroll:true});
  }
  else if(t.closest('.shot')){
    const shot=t.closest('.shot');
    if(!shot.querySelector('[data-slot]')){
      $('zoom').querySelector('img').src=shot.querySelector('img').src;$('zoom').showModal();
    }
  }
  else if(b?.id==='close'||t===$('zoom'))$('zoom').close();
});
document.addEventListener('keydown',e=>{
  if(e.key==='Enter'&&e.target.classList?.contains('shot'))e.target.click();
});
tab('timeline');paintClock();paintList();
