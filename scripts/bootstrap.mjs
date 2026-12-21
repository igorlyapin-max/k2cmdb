import schema from '../src/K2/schema.json' with {type:'json'};
import { readFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';

const catalog = JSON.parse(readFileSync(new URL('../src/K2/catalog.json',import.meta.url)));
const {CMDBUILD_BASE_URL:url,CMDBUILD_USERNAME:user,CMDBUILD_PASSWORD:pass,CMDBUILD_SESSION_ID:session}=process.env;
if(!url || !(session || user && pass)) throw Error('Задайте CMDBUILD_BASE_URL и CMDBUILD_USERNAME/PASSWORD или CMDBUILD_SESSION_ID');
const base = url.replace(/\/$/,'')+'/services/rest/v3/';
if(!/^https:|^http:\/\/(localhost|127\.0\.0\.1)(:|\/)/.test(base)) throw Error('Требуется HTTPS');
const flags=new Set(process.argv.slice(2)), apply=flags.has('--apply'), remove=flags.has('--delete-test');
if(remove && apply && !flags.has('--confirm-empty-test')) throw Error('Требуется --confirm-empty-test');
let changes=0;
async function api(path,method='GET',body){
  if(method!=='GET'){
    changes++;
    if(!apply){console.log(method,path,body?.name||'');return}
  }
  const headers={'CMDBuild-View':'admin',...(session?{'CMDBuild-Authorization':session}:
    {Authorization:'Basic '+Buffer.from(user+':'+pass).toString('base64')})};
  if(body && !(body instanceof FormData)){headers['Content-Type']='application/json';body=JSON.stringify(body)}
  const res=await fetch(base+path,{method,headers,body,redirect:'error'});
  const json=res.status===204?{}:await res.json();
  if(!res.ok||json.success===false) throw Error(method+' '+path+' '+res.status+' '+JSON.stringify(json.messages)?.slice(0,400));
  return json.data;
}
const grants=(await api('sessions/current')).rolePrivileges;
if(!grants.admin_classes_modify || !grants.admin_domains_modify || flags.has('--ui')&&!grants.admin_uicomponents_modify)
  throw Error('Недостаточно административных прав');
const classes=new Map((await api('classes?limit=10000&detailed=true')).map(c=>[c.name,c]));
const domains=new Set((await api('domains?limit=10000')).map(d=>d.name));
const attr=(name,description,type='string')=>({name,description,type,mode:'write',active:true,...(type==='string'?{maxLength:512}:{})});
const flagsHr=[...schema.flags,schema.bindings.find(a=>a.name==='HrRobotExcluded')];
const bindings=schema.bindings.filter(a=>a.name!=='HrRobotExcluded');
const tests=[],relations=[];
for(const [type,{fields,label,links}] of Object.entries(catalog)){
  const name='K2Test'+type;
  tests.push({name,description:'Тест Кадры: '+label,attributes:[...flagsHr,...bindings,...Object.values(fields).map(f=>attr(f.target,f.label,f.type))]});
  for(const target in links)relations.push(['K2'+type+'To'+target,name,'K2Test'+target,catalog[target].label]);
}
tests.push({name:'K2TestBusinessObject',description:'Тест Кадры: Бизнес-объект',attributes:flagsHr});
relations.push(['K2Responsible','K2TestBusinessObject','K2TestPerson','Ответственный']);
relations.push(['K2TestOwner','K2TestBusinessObject','K2TestPerson','Владелец','N:1']);
relations.push(['K2IdentityPerson','K2PersonIdentity','K2TestPerson','Физическое лицо','N:1']);

if(remove){
  if(classes.has('K2PersonIdentity')&&(await api('classes/K2PersonIdentity/cards?limit=1')).length)
    throw Error('Существуют кадровые привязки физлиц');
  for(const t of tests)if(classes.has(t.name)){
    if(classes.get(t.name).description!==t.description || (await api('classes/'+t.name+'/cards?limit=1')).length)
      throw Error('Чужой или непустой класс '+t.name);
  }
  for(const [name,source,destination] of relations)if(domains.has(name)){
    const d=await api('domains/'+name);
    if(d.source!==source||d.destination!==destination)throw Error('Чужой домен '+name);
  }
  if(domains.has('K2TestOwner')&&(await api('classes/K2TestBusinessObject/attributes')).some(a=>a.name==='Owner'&&a.domain==='K2TestOwner'))
    await api('classes/K2TestBusinessObject/attributes/Owner','DELETE');
  if(domains.has('K2IdentityPerson')&&(await api('classes/K2PersonIdentity/attributes')).some(a=>a.name==='PersonCard'&&a.domain==='K2IdentityPerson'))
    await api('classes/K2PersonIdentity/attributes/PersonCard','DELETE');
  for(const [name] of relations)if(domains.has(name))await api('domains/'+name,'DELETE');
  for(const t of tests.reverse())if(classes.has(t.name))await api('classes/'+t.name,'DELETE');
}else{
  for(const {name,description,attributes} of [...schema.technical,...tests]){
    const path='classes/'+name;
    if(!classes.has(name))await api('classes','POST',{name,description,type:'standard',active:true,prototype:false});
    else if(classes.get(name).description!==description)throw Error('Занято имя '+name);
    const existing=classes.has(name)||apply?await api(path+'/attributes'):[];
    for(const a of attributes){
      const prev=existing.find(t=>t.name===a.name);
      if(!prev)await api(path+'/attributes','POST',a);
      else if(prev.type!==a.type || a.unique&&!prev.unique || !prev.active)throw Error('Несовместимое поле '+name+'.'+a.name);
    }
  }
  for(const [name,source,destination,label,cardinality='N:N'] of relations){
    if(!domains.has(name)) await api('domains','POST',{name,source,destination,description:'Кадры: '+label,
      descriptionDirect:label,descriptionInverse:'Связанные объекты',cardinality,active:true,sourceEditable:true,targetEditable:true});
    else{
      const old=await api('domains/'+name);
      if(old.source!==source||old.destination!==destination||old.cardinality!==cardinality)throw Error('Другой домен '+name);
    }
  }
  const testPath='classes/K2TestBusinessObject/attributes';
  const owner=classes.has('K2TestBusinessObject')||apply?(await api(testPath)).find(a=>a.name==='Owner'):null;
  if(!owner)await api(testPath,'POST',{...attr('Owner','Владелец','reference'),domain:'K2TestOwner',direction:'direct'});
  else if(owner.type!=='reference'||owner.domain!=='K2TestOwner'||owner.direction!=='direct'||!owner.active)throw Error('Неверная ссылка Owner');
  const path='classes/K2PersonIdentity/attributes';
  const ref=classes.has('K2PersonIdentity')||apply?(await api(path)).find(a=>a.name==='PersonCard'):null;
  if(!ref)await api(path,'POST',{...attr('PersonCard','Физическое лицо','reference'),domain:'K2IdentityPerson',direction:'direct'});
  else if(ref.type!=='reference'||ref.domain!=='K2IdentityPerson'||ref.direction!=='direct'||!ref.active)throw Error('Неверная ссылка PersonCard');
  const settings='classes/HrSyncSettings/cards';
  if((!classes.has('HrSyncSettings')&&!apply)||!(await api(settings)).some(x=>x.Code==='K2'))
    await api(settings,'POST',schema.settings);
  const config='classes/K2SchemaConfig/cards';
  if((!classes.has('K2SchemaConfig')&&!apply)||!(await api(config)).some(x=>x.RecordKey==='active')){
    const entities=Object.fromEntries(tests.slice(0,-1).map((t,i)=>{
      const type=Object.keys(catalog)[i]
      return [type,{className:t.name,label:t.description,flag:'IsInactive',reason:'InactiveReason',full:true,
        links:Object.fromEntries(Object.keys(catalog[type].links).map(k=>[k,'K2'+type+'To'+k]))}]
    }))
    await api(config,'POST',{Description:'active',RecordKey:'active',Payload:JSON.stringify({version:schema.version,entities,business:{}})})
  }
  if(flags.has('--ui')){
    for(const [name,description,path] of [['K2Import','Кадровая выгрузка','components/widget'],['K2ResourceTransfer','Перепривязать ресурсы','components/widget'],['K2Mapping','Настройка кадровой интеграции','custompages']]){
      const old=(await api(path)).find(x=>x.name===name);
      if(old&&!flags.has('--replace-ui')&&!(flags.has('--replace-widgets')&&path==='components/widget'))continue;
      const data=new FormData();
      data.append('data',new Blob([JSON.stringify({name,description,active:true,devices:['default']})],{type:'application/json'}));
      const bytes=execFileSync('zip',['-q','-j','-',name+'.js'],{cwd:new URL('../ui/',import.meta.url)});
      data.append('file_0',new Blob([bytes],{type:'application/zip'}),name+'.zip');
      await api(path+(old?'/'+old._id:''),old?'PUT':'POST',data);
    }
    for(const type in catalog){
      const path='classes/K2Test'+type;
      if(!apply&&!classes.has('K2Test'+type))continue;
      const cls=await api(path);
      const widgets=[['K2Import','Кадровая выгрузка']]
      if(type==='Person')widgets.push(['K2ResourceTransfer','Перепривязать ресурсы'])
      const count=cls.widgets.length
      for(const [kind,label] of widgets)if(!cls.widgets.some(x=>x._type===kind)){
        const id=randomUUID();
        cls.widgets.push({_id:id,_type:kind,_config:'WidgetId="'+id+'"',_label:label,_active:true,_required:false,
          _alwaysenabled:true,_hideincreation:kind==='K2ResourceTransfer',_hideinedit:false,_inline:false});
      }
      if(cls.widgets.length!==count)await api(path,'PUT',cls);
    }
  }
}
console.log(apply?'Применено':'План',changes);
