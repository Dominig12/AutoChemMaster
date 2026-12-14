'use strict';
const $=id=>document.getElementById(id);
let catalog=[],devices=[],selected=null,lastReplans=0;
async function api(path,body){
  const res=await fetch('/api/'+path,body===undefined?{}:{method:'POST',headers:{'Content-Type':'application/json','X-AutoChem':'1'},body:JSON.stringify(body)});
  const text=await res.text();let data;try{data=JSON.parse(text)}catch{data=text}
  if(!res.ok)throw Error(data?.error||data?.detail||text||res.status);
  return data;
}
const showError=e=>$('error').textContent=e.message;
function action(id,fn){$(id).onclick=async()=>{try{$('error').textContent='';$(id).disabled=true;await fn()}catch(e){showError(e)}finally{$(id).disabled=false}}}
async function loadCatalog(){
  const c=await api('catalog');catalog=c.reagents;
  $('catalog').textContent=c.revision+' · '+catalog.length+' реагентов · '+c.reactionCount+' реакций · '+c.diagnostics.length+' диагностик';
  renderList();
}
function renderList(){
  const term=$('search').value.toLowerCase();$('list').replaceChildren();
  for(const r of catalog.filter(r=>(r.name+' '+r.path).toLowerCase().includes(term)).slice(0,400)){
    const b=document.createElement('button');b.className='reagent'+(r.path===selected?.path?' active':'');
    b.textContent=r.name;const s=document.createElement('small');s.textContent=r.path;b.append(s);
    b.onclick=()=>{selected=r;$('selected').textContent=r.name;renderList();$('steps').replaceChildren();$('tree').textContent='';void fermiInfo(r.path);};
    $('list').append(b);
  }
}
async function fermiInfo(path){try{const rows=await api('fermi?reagent='+encodeURIComponent(path));if(selected?.path!==path)return;$('fermiInfo').textContent=rows.map(r=>r.name+': '+(r.eligible?'Fermi — экспериментально доступен':r.reasons.join('; '))).join('\n')}catch(e){if(selected?.path===path)$('fermiInfo').textContent=e.message}}
function device(){return devices[Number($('device').value)]}
function inventory(){const d=device()?.value;$('inventory').textContent=d?'Ёмкость '+d.beakerVolume+'/'+d.beakerCapacity+' u | Хранилище '+d.storedVolume+'/'+d.storageCapacity+' u | Энергия '+d.energy+' | pH '+d.beakerPH:'Нет активного раздатчика'}
async function refresh(){const old=device();devices=await api('dispensers');$('device').replaceChildren();devices.forEach((d,i)=>$('device').append(new Option(d.identity.streamId+' · '+d.value.beakerVolume+'/'+d.value.beakerCapacity+' u',i)));if(old){const i=devices.findIndex(d=>d.identity.streamId===old.identity.streamId&&d.generation===old.generation);if(i>=0)$('device').value=i;}$('status').textContent=devices.length?'Подключено':'Нет активного окна';inventory()}
function request(){const d=device();if(!selected||!d)throw Error('Выберите реагент и активный раздатчик');return {identity:d.identity,generation:d.generation,reagent:selected.path,amount:Number($('amount').value),allowThermal:$('thermal').checked,allowFermi:$('fermi').checked,allowPHAdjustment:$('adjustPH').checked,minimumPurity:Number($('purity').value)/100,optimizePurity:$('optimizePurity').checked,autoRecover:$('autoRecover').checked,resumeExisting:$('resumeExisting').checked}}
function renderPlan(p){$('quality').textContent='Расчётная чистота: '+(p.estimatedPurity==null?'неизвестна':(p.estimatedPurity*100).toFixed(2)+'%')+' · '+p.expected+' u';$('steps').replaceChildren();for(const warning of p.warnings){const v=document.createElement('p');v.textContent=warning;$('steps').append(v)}p.steps.forEach((s,i)=>{const v=document.createElement('div');v.className='step';v.textContent=(i+1)+'. '+s.description+(s.fermi?' · Fermi '+s.fermi.ticks+' тиков · чистота ~'+(s.fermi.estimatedPurity*100).toFixed(1)+'%':'')+(s.estimatedTemperature!=null?' · ~'+Number(s.estimatedTemperature).toFixed(2)+' K':'')+(s.estimatedPH!=null?' · pH ~'+Number(s.estimatedPH).toFixed(2):'');$('steps').append(v)})}
action('save',async()=>{await api('config',{origin:$('origin').value,readKey:$('read').value,actionKey:$('action').value,buildPath:$('path').value||null});$('read').value=$('action').value='';await refresh()});
action('refresh',refresh);
action('browse',async()=>{const r=await api('folder',{});if(r.path)$('path').value=r.path});
action('parse',async()=>{$('catalog').textContent='Парсинг исходников…';await api('catalog',{path:$('path').value});await loadCatalog()});
action('plan',async()=>{const r=request();renderPlan(await api('plan',r));$('tree').textContent=JSON.stringify(await api('tree?reagent='+encodeURIComponent(r.reagent)+'&amount='+r.amount),null,2)});
action('run',async()=>{lastReplans=0;renderPlan(await api('synthesis',request()))});
action('stop',async()=>{await api('stop',{})});
$('search').oninput=renderList;$('device').onchange=inventory;
async function poll(){try{const s=await api('synthesis');$('progress').max=Math.max(1,s.total);$('progress').value=s.completed;$('runStatus').textContent=s.state+' · '+s.completed+'/'+s.total+(s.replans?' · перепланирований: '+s.replans:'')+' · '+s.message;if(s.replans>lastReplans){renderPlan(await api('synthesis/plan'));lastReplans=s.replans;}if(s.state==='running'||s.state==='replanning'){$('run').disabled=true;$('plan').disabled=true;}else{$('run').disabled=false;$('plan').disabled=false;}}catch(e){showError(e)}finally{setTimeout(poll,500)}}
(async()=>{try{const c=await api('config');$('origin').value=c.origin;$('path').value=c.buildPath||'';if(c.catalogExists)await loadCatalog();if(c.configured)await refresh()}catch(e){showError(e)}poll()})();
