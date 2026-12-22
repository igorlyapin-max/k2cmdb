const $=id=>document.getElementById(id)
const admin=new URLSearchParams(location.search).has('admin')
const resources=new URLSearchParams(location.search).has('resources')
const detail=$('detail'), type=$('type')
let ctx,types,classes,current,searchTimer,sequence=0
function el(tag,text='',props={}){
  const n=document.createElement(tag);n.textContent=text;Object.assign(n,props);return n
}
function status(message,error=false){$('status').textContent=message;$('status').className=error?'error':''}
function showError(error){status(error.message,true)}
window.onunhandledrejection=e=>showError(e.reason)
async function api(path,body,method=body?'POST':'GET'){
  const res=await fetch('api/v1/'+path,{method,headers:{'Content-Type':'application/json','X-K2':'1'},body:JSON.stringify(body)})
    .catch(()=>{throw Error('Нет связи с сервисом кадровой интеграции')})
  if(res.status===429)throw Error('Слишком много попыток. Повторите через минуту.')
  if(res.status===204)return
  const data=await res.json().catch(()=>{throw Error('Сервис кадровой интеграции недоступен')})
  if(!res.ok){
    if(admin&&res.status===401&&data.title==='Требуется вход в K2')location.reload()
    throw Error(data.title||'Ошибка '+res.status)
  }
  return data
}
function btn(name,fn,cls='',refresh){
  return el('button',name,{className:cls,onclick:async e=>{
    const b=e.currentTarget;b.disabled=true
    try{await fn(b)}catch(err){showError(err)}finally{if(refresh)refresh();else b.disabled=false}
  }})
}
function choices(options,value){
  const n=el('select')
  for(const [k,label] of Object.entries(options))n.add(new Option(label,k,false,k===value))
  return n
}
function table(head,rows){
  const t=el('table'),tr=t.insertRow()
  for(const title of head){
    const th=el('th')
    th.append(title)
    tr.append(th)
  }
  for(const row of rows){
    const tr=t.insertRow()
    for(const cell of row)tr.insertCell().append(cell instanceof Node?cell:String(cell??''))
  }
  return t
}
function records(headers,rows,cells,{placeholder,empty,state,filterTitle='Статус'}){
  if(!rows.length)return el('p',empty)
  const box=el('div','',{className:'records'})
  const tools=el('div','',{className:'row'})
  const query=el('input','',{type:'search',placeholder})
  query.setAttribute('aria-label',placeholder)
  const filter=choices({'':filterTitle+': все',...Object.fromEntries(rows.map(r=>[state(r),state(r)]))},'')
  filter.setAttribute('aria-label',filterTitle)
  tools.append(query,filter)
  const grid=el('div','',{className:'records-grid'}),pager=el('footer')
  const size=30
  let offset=0
  function draw(){
    const term=query.value.trim().toLowerCase()
    const matches=rows.filter(r=>(!filter.value||filter.value===state(r))&&
      (!term||Object.values(r).some(v=>String(v??'').toLowerCase().includes(term))))
    grid.replaceChildren(table(headers,matches.slice(offset,offset+size).map(cells)))
    pager.replaceChildren(el('span',matches.length?(offset+1)+'–'+Math.min(matches.length,offset+size)+' из '+matches.length:'Совпадений нет'))
    if(offset)pager.append(btn('Назад',()=>{offset-=size;draw()}))
    if(offset+size<matches.length)pager.append(btn('Далее',()=>{offset+=size;draw()}))
  }
  query.oninput=filter.onchange=()=>{offset=0;draw()}
  box.append(tools,grid,pager)
  draw()
  return box
}
function request(){
  return {type:type.value,id:current,cardId:ctx.id,className:ctx.className,card:ctx.card,readOnly:ctx.readOnly}
}
const markers={
  Imported:['\uf058','Уже импортирован в CMDBuild'],
  Current:['\uf0c1','Привязан к текущей карточке'],
  Excluded:['\uf023','Не управляется кадровым роботом'],
  Conflict:['\uf071','Конфликт привязки']
}
function marker(state){
  const info=markers[state]
  if(!info)return ''
  const icon=el('span',info[0],{className:'marker '+state,title:info[1]})
  icon.setAttribute('role','img')
  icon.setAttribute('aria-label',info[1])
  return icon
}
function assignment(job){
  const desc=el('span','',{className:'assignment'})
  const path=job.managerialPath.join(' → ')
  const identity=[job.legalEntity,job.employeeId?'Таб. № '+job.employeeId:''].filter(Boolean)
  desc.append(el('span',job.position),el('span',path,{className:'path'}))
  if(job.incomplete)desc.append(el('small','Неполная структура',{className:'warning'}))
  desc.append(el('small',identity.join(' · ')))
  return desc
}
function result(item){
  const b=btn('',()=>select(item.id))
  b.dataset.id=item.id
  b.dataset.state=item.importStatus
  b.setAttribute('aria-pressed','false')
  const title=el('span','',{className:'result-title'})
  title.append(el('strong',item.name),marker(item.importStatus))
  b.append(title,...item.assignments.map(assignment))
  if(!item.assignments.length)b.append(el('small',item.id))
  return b
}
function keepSelectionVisible(){
  const results=$('results')
  const selected=results.querySelector('[aria-pressed="true"] .result-title')
  if(!selected)return
  const view=results.getBoundingClientRect(),title=selected.getBoundingClientRect()
  if(title.top<view.top||title.bottom>view.bottom)
    results.scrollTop+=selected.parentElement.getBoundingClientRect().top-view.top
}
function scheduleSearch(manual=false){
  clearTimeout(searchTimer)
  const rev=++sequence
  const term=$('term').value.trim()
  current=null
  $('results').replaceChildren()
  $('count').textContent=''
  detail.replaceChildren()
  document.body.classList.remove('comparing')
  status('')
  if(!term)return
  if(!manual&&term.length<3){
    $('count').textContent='Минимум 3 символа для автопоиска'
    return
  }
  async function run(){
    $('count').textContent='Поиск…'
    try{
      const data=await api('catalog/search',{type:type.value,term,cardId:ctx.id})
      if(rev!==sequence)return
      $('results').replaceChildren(...data.items.map(result))
      $('results').scrollTop=0
      $('count').textContent=data.total>data.limit
        ?'Показано '+data.limit+' из '+data.total+'. Уточните запрос.'
        :data.total?'Найдено: '+data.total:'Совпадений нет'
    }catch(err){
      if(rev!==sequence)return
      $('count').textContent=''
      showError(err)
    }
  }
  if(manual)run()
  else searchTimer=setTimeout(run,400)
}
function fill(fields){
  parent.postMessage({action:'k2-fill',fields},location.origin)
}
async function dependencies(box){
  const rows=await api('import/dependencies/preview',request())
  const checks=rows.map(r=>el('input','',{type:'checkbox',value:r.type+':'+r.id,disabled:!['Создать','Связать'].includes(r.state)}))
  box.replaceChildren(table(['','Тип','Объект','Действие'],rows.map((r,i)=>[checks[i],types[r.type].label,r.name,r.state])))
  if(checks.some(n=>!n.disabled))box.append(btn('Подтвердить импорт',async()=>{
    const selected=checks.filter(n=>n.checked).map(n=>n.value)
    if(!selected.length)throw Error('Не выбраны объекты')
    await api('import/dependencies/apply',{...request(),selected})
    await dependencies(box);status('Связи обновлены')
  },'primary'))
}
function display(value){
  if(value===null||value===undefined||value==='')return '—'
  if(typeof value==='boolean')return value?'Да':'Нет'
  return String(value)
}
function comparison(rows){
  const view=table(['Атрибут','Сейчас в CMDBuild','После синхронизации'],
    rows.map(r=>[r.label,display(r.current),display(r.after)]))
  view.className='comparison'
  rows.forEach((r,i)=>{
    if(r.changed)view.rows[i+1].className='changed'
  })
  return view
}

async function checkCandidates(q,rev){
  if(q.type!=='Person'||q.readOnly||ctx.card.HrExternalId)return false
  const matches=await api('import/candidates',{id:q.id})
  if(rev!==sequence)return true
  if(!matches.length)return false
  const box=el('div')
  const buttons=[]
  let choice=0
  async function choose(c,b){
    const n=++choice
    buttons.forEach(x=>x.setAttribute('aria-pressed',String(x===b)))
    box.replaceChildren()
    status('Сравнение с карточкой № '+c.id)
    const view=await api('import/enrichment',{id:q.id,cardId:c.id})
    if(rev!==sequence||n!==choice)return
    const apply=btn('Обогатить существующую',()=>{
      if(view.excluded&&!confirm('Снять запрет «Не управляется кадровым роботом» с карточки № '+c.id+'?'))return
      parent.postMessage({action:'k2-enrich',className:view.className,cardId:c.id,token:view.token,confirmRestore:view.excluded},location.origin)
    },'primary')
    box.append(el('h3','Карточка № '+c.id),comparison(view.rows),apply)
    status('После сохранения карточкой будет управлять кадровый робот')
  }
  const list=el('div','',{className:'candidates'})
  for(const c of matches){
    const b=btn('',()=>choose(c,b))
    b.setAttribute('aria-pressed','false')
    b.append(el('strong',[c.name,'№ '+c.id,c.code].filter(Boolean).join(' · ')),
      el('small',(c.excluded?'Не управляется кадровым роботом':'Ручная карточка')+' · Ресурсов: '+c.resources))
    buttons.push(b)
    list.append(b)
  }
  detail.replaceChildren(el('h2',matches[0].name),el('h3','Совпадения ФИО в CMDBuild'),list,box)
  detail.append(btn('Это другой человек',async()=>{
    const n=++choice
    if(q.cardId&&matches.some(c=>String(c.id)===String(q.cardId))){
      scheduleSearch(true)
      $('term').focus()
      status('Текущая карточка отклонена. Выберите другую запись HR.')
      return
    }
    const data=await api('import/preview',q)
    if(rev===sequence&&choice===n)showPreview(q,data,rev,matches)
  }))
  status('Проверьте совпадения ФИО: '+matches.length)
  return true
}
function showPreview(q,data,rev,reviewed=[]){
  const bound=ctx.card.HrExternalId===q.id||data.importStatus==='Current'
  const hasChanges=Object.keys(data.fields).length>0
  const title=el('h2')
  title.append(marker(data.importStatus),data.name)
  const selected=$('results').querySelector('[aria-pressed="true"]')
  if(selected&&selected.dataset.state!==data.importStatus){
    selected.dataset.state=data.importStatus
    selected.querySelector('.marker')?.remove()
    selected.querySelector('.result-title').append(marker(data.importStatus))
  }
  detail.replaceChildren(title)
  if(data.cmdbCardId&&data.cmdbCardId!==String(ctx.id)){
    const path='/cmdbuild/ui/#classes/'+encodeURIComponent(q.className)+'/cards/'+encodeURIComponent(data.cmdbCardId)+'/view'
    const text=data.importStatus==='Imported'?'Открыть для синхронизации':'Открыть карточку'
    detail.append(el('a',text+' № '+data.cmdbCardId,{href:path,target:'_blank',rel:'noopener'}))
  }
  if(data.alternatives?.length>1){
    const label=el('label','Идентификатор HR')
    const pick=choices(Object.fromEntries(data.alternatives.map(id=>[id,id])),data.sourceId)
    pick.onchange=()=>select(pick.value)
    label.append(pick)
    detail.append(label)
  }else detail.append(el('small','Идентификатор HR: '+data.sourceId))
  detail.append(comparison(data.rows))
  const actions=el('footer')
  const apply=btn('Импорт\\синхронизация',async()=>{
    // A profile, HR record or binding can change while the comparison is open.
    let latest
    try{latest=await api('import/preview',q)}
    catch(err){
      if(rev===sequence){
        detail.replaceChildren(btn('Повторить проверку',()=>select(q.id)))
        showError(err)
      }
      return
    }
    if(rev!==sequence)return
    if(latest.blocked||JSON.stringify(latest)!==JSON.stringify(data)){
      showPreview(q,latest,rev)
      if(!latest.blocked&&Object.keys(latest.fields).length)status('Данные изменились. Проверьте обновлённое сравнение.',true)
      return
    }
    if(q.type==='Person'&&latest.importStatus==='New'){
      const matches=await api('import/candidates',{id:q.id})
      if(rev!==sequence)return
      if(JSON.stringify(matches)!==JSON.stringify(reviewed))return select(q.id)
    }
    fill(latest.fields)
  },'primary')
  apply.disabled=!!data.blocked||!hasChanges
  actions.append(apply)
  if(bound&&!ctx.readOnly&&!ctx.card.HrRobotExcluded&&!data.blocked)actions.append(unbind())
  detail.append(actions)
  if(ctx.id&&bound&&!data.blocked&&data.importStatus==='Current'&&Object.keys(types[q.type].links).length){
    const box=el('div')
    detail.append(btn('Импортировать связанные объекты',()=>dependencies(box)),box)
  }
  status(data.blocked||(!hasChanges?'Карточка актуальна':ctx.id&&!bound?'Ручная привязка · после сохранения действует весь профиль':''))
}
async function select(id){
  const rev=++sequence
  current=id
  detail.replaceChildren()
  status('Сравнение данных…')
  document.body.classList.add('comparing')
  for(const b of $('results').children)b.setAttribute('aria-pressed',String(b.dataset.id===id))
  keepSelectionVisible()
  const q=request()
  try{
    if(await checkCandidates(q,rev)||rev!==sequence)return
    const preview=await api('import/preview',q)
    if(rev===sequence)showPreview(q,preview,rev)
  }catch(err){
    if(rev!==sequence)return
    detail.append(btn('Повторить проверку',()=>select(id)))
    showError(err)
  }
}
function unbind(){
  return btn('Снять привязку',async()=>{
    const q=request(),rev=sequence
    const path='import/unbind/preview'
    const {token}=await api(path,q)
    if(rev!==sequence||!confirm('Отключить автоматизацию для этой карточки?'))return
    const {fields}=await api(path,{...q,token,confirm:true})
    if(rev===sequence)fill(fields)
  })
}
async function widget(){
  if(resources){
    const {transfer}=await import('./resources.js')
    return transfer({ctx,api,el,btn,table,records,status,detail,classes})
  }
  const t=Object.keys(classes).find(k=>classes[k]===ctx.className)
  if(!t)throw Error('Нет профиля для класса '+ctx.className)
  type.value=t
  type.hidden=true
  $('heading').textContent=types[t].label
  $('context').textContent=ctx.id?'Карточка № '+ctx.id:'Новая карточка'
  if(ctx.card.HrExternalId){
    $('browse').hidden=true
    document.body.classList.add('bound')
    await select(ctx.card.HrExternalId)
    return
  }
  status('')
  const input=$('term')
  new ResizeObserver(keepSelectionVisible).observe($('results'))
  if(['Person','Employee','Employment'].includes(t))input.placeholder='ФИО, табельный номер или код'
  input.oninput=()=>scheduleSearch()
  $('search').onsubmit=e=>{e.preventDefault();scheduleSearch(true)}
  input.disabled=false
  $('search').querySelector('button').disabled=false
  if(ctx.id&&!ctx.readOnly){
    try{
      const key='k2.audit.search'
      const hint=JSON.parse(sessionStorage.getItem(key))
      if(hint&&hint.className===ctx.className&&hint.card===String(ctx.id)){
        sessionStorage.removeItem(key)
        if(hint.until>Date.now()&&hint.type===t){
          input.value=hint.hr
          scheduleSearch(true)
        }
      }
    }catch{/* Storage may be disabled in an embedded view. Manual search still works. */}
  }
  input.focus()
}
async function init(){
  if(admin){
    document.body.className='admin'
    const {setup}=await import('./settings.js')
    await setup({api,el,btn,table,choices,records,status,type,detail})
  }else{
    ;({types,classes}=await api('catalog/types'))
    for(const [key,s] of Object.entries(types))type.add(new Option(s.label,key))
    if(parent===window)throw Error('Откройте кадровый виджет из карточки CMDBuild')
    window.addEventListener('message',e=>{
      if(ctx||e.origin!==location.origin||e.source!==parent||e.data?.action!=='k2-card')return
      ctx=e.data;widget()
    })
    parent.postMessage({action:'k2-ready'},location.origin)
  }
}
init().catch(showError)
