const root='audit/data/'
const states={Ready:'В очереди',Running:'Выполняется',Completed:'Завершён',Interrupted:'Прерван',Failed:'Ошибка'}
const kinds={Pair:'Похожие карточки',HR:'Совпадение с HR',Missing:'Нет в HR',Conflict:'Конфликт',Unbound:'Без привязки'}
Object.assign(kinds,{Drift:'Расхождения атрибутов',Excluded:'Ручное управление'})
const date=value=>new Date(value).toLocaleString('ru-RU')

export async function audit({api,el,btn,table,choices,label,fold,detail:box,status,startMerge,changed,leave,writing}){
  if(!document.getElementById('audit-style'))
    document.head.append(el('link','',{id:'audit-style',rel:'stylesheet',href:'audit.css'}))
  let data=await api(root+'status')
  if(!box.isConnected)return
  box.className='data-audit'
  const summary=el('div'),title=el('div','',{className:'row operations-title'})
  const refresh=btn('Обновить',()=>read(true))
  const run=btn('Запустить аудит',async()=>{
    await api('audit/data',{})
    if(box.isConnected)await read(false)
  },'primary',()=>{run.disabled=['Ready','Running'].includes(data.latest?.state)})
  title.append(el('h2','Аудит данных'),run,refresh)
  const schedule=fold('Расписание аудита')
  const enabled=el('input','',{type:'checkbox',checked:!!data.settings.enabled})
  const hours=el('input','',{type:'number',min:1,max:8760,value:data.settings.hours})
  const next=el('small')
  function scheduleText(){
    next.textContent=data.settings.enabled?'Следующий запуск: '+date(data.settings.nextAt*1000):'Расписание отключено'
  }
  const save=btn('Сохранить расписание',async()=>{
    const result=await writing(box,()=>api(root+'settings',{enabled:enabled.checked,hours:Number(hours.value)},'PUT'))
    if(!box.isConnected)return
    data.settings=result.settings
    scheduleText()
    save.disabled=true
    leave()
    status('Расписание сохранено')
  },'primary',dirty)
  function dirty(){
    save.disabled=enabled.checked===!!data.settings.enabled&&Number(hours.value)===data.settings.hours
    if(save.disabled)leave()
    else changed()
  }
  schedule.oninput=dirty
  save.disabled=true
  schedule.append(label('Запускать автоматически',enabled),label('Интервал, ч',hours),save)
  scheduleText()
  const type=choices({'':'Все типы',...data.types},'')
  const kind=choices({'':'Все результаты',...kinds},'')
  const state=choices({open:'Открытые',rejected:'Отклонённые',all:'Все'},'open')
  const query=el('input','',{type:'search',placeholder:'Номер карточки, название или ключ HR'})
  const filters=el('form','',{className:'row'})
  filters.append(label('Тип',type),label('Совпадение',kind),label('Статус',state),label('Поиск',query),el('button','Найти'))
  const selection=new Set(),tools=el('div','',{className:'row audit-selection'})
  const grid=el('div','',{className:'audit-grid'}),pager=el('footer')
  box.append(title,summary,next,schedule,filters,tools,grid,pager)
  let selectedClass='',revision=0,generation=0,offset=0,timer
  const limit=30
  box.addEventListener('dispose',()=>clearTimeout(timer),{once:true})
  function updateSelection(){
    for(const c of grid.querySelectorAll('input[data-class]')){
      c.disabled=!!selection.size&&c.dataset.class!==selectedClass
      c.checked=!c.disabled&&selection.has(c.value)
    }
    tools.replaceChildren()
    if(!selection.size)return
    const action=btn('Объединить выбранные',()=>startMerge(selectedClass,[...selection]))
    action.disabled=selection.size<2
    tools.append(el('strong',selectedClass+' · выбрано: '+selection.size),action,btn('Снять выбор',()=>{
      selection.clear();updateSelection()
    }))
  }
  function card(row,other=false){
    const id=other?row.other:row.card
    const name=other?row.otherName:row.name
    const bound=other?row.otherBound:row.bound
    const excluded=other?row.otherExcluded:row.excluded
    const cell=el('div')
    const check=el('input','',{type:'checkbox',value:id})
    check.dataset.class=row.className
    check.setAttribute('aria-label','Выбрать карточку № '+id)
    check.onchange=()=>{
      selectedClass=row.className
      if(check.checked)selection.add(id)
      else selection.delete(id)
      updateSelection()
    }
    const url='/cmdbuild/ui/#classes/'+encodeURIComponent(row.className)+'/cards/'+encodeURIComponent(id)
    cell.append(check,el('a','№ '+id+' · '+(name||'Без названия'),{href:url+'/view',target:'_blank',rel:'noopener'}),
      el('small',[bound?'HR: '+bound:'Без привязки',excluded?'Исключена из управления':''].filter(Boolean).join(' · ')))
    const edit=el('a',bound?'Обогатить через виджет':'Привязать через виджет',{href:url+'/edit',target:'_top'})
    if(!other&&row.hr&&!bound){
      edit.onclick=()=>{
        try{sessionStorage.setItem('k2.audit.search',JSON.stringify({className:row.className,card:id,
          hr:row.hr,type:row.type,until:Date.now()+300000}))}catch{/* The HR key is also shown in the table. */}
      }
    }
    cell.append(edit)
    return cell
  }
  function cells(row){
    const match=el('div',kinds[row.kind])
    match.append(el('small',row.reason))
    if(row.score)match.append(el('strong',row.score+' / 100'))
    const target=row.hr?el('div',row.otherName):row.other?card(row,true):'—'
    if(row.hr)target.append(el('small','HR: '+row.hr))
    const actions=el('div')
    if(row.rejectedAt)actions.append(el('small','Отклонено: '+row.actor+' · '+date(row.rejectedAt)),el('div',row.rejection))
    else{
      if(row.kind==='Pair')actions.append(btn('Объединить',()=>startMerge(row.className,[row.card,row.other])))
      actions.append(btn('Отклонить',async()=>{
        const reason=prompt('Отклонить результат для карточки № '+row.card+'? Причина (необязательно):')
        if(reason===null)return
        await api('audit/dismiss',{id:row.id,fingerprint:row.fingerprint,reason})
        if(box.isConnected)await list(offset)
      }))
    }
    return [data.types[row.type],card(row),target,match,actions]
  }
  async function list(start=0){
    const rev=++revision
    const runId=data.published?.id||0
    const params=new URLSearchParams({type:type.value,kind:kind.value,state:state.value,q:query.value.trim(),offset:start,limit,runId})
    grid.replaceChildren(el('p','Загрузка…'))
    pager.replaceChildren()
    try{
      const {total,items}=await api('audit/findings?'+params)
      if(!box.isConnected||rev!==revision)return
      if(start&&!items.length)return list(total?Math.floor((total-1)/limit)*limit:0)
      offset=start
      grid.replaceChildren(items.length?table(['Тип','Карточка','Сопоставление','Основание','Решение'],items.map(cells)):
        el('p',runId?'Совпадений нет':'Нет завершённых проверок'))
      pager.append(el('span',total?(offset+1)+'–'+(offset+items.length)+' из '+total:'Всего: 0'))
      if(offset)pager.append(btn('Назад',()=>list(offset-limit)))
      if(offset+items.length<total)pager.append(btn('Далее',()=>list(offset+limit)))
      updateSelection()
    }catch(err){if(rev===revision&&box.isConnected)grid.replaceChildren(el('p',err.message,{className:'error'}))}
  }
  filters.onsubmit=e=>{e.preventDefault();list()}
  type.onchange=()=>{selection.clear();updateSelection();list()}
  kind.onchange=state.onchange=()=>list()
  query.onsearch=()=>list()
  function display(){
    const {latest,published}=data
    run.disabled=['Ready','Running'].includes(latest?.state)
    summary.replaceChildren()
    if(latest){
      summary.append(el('p','Запуск № '+latest.id+' · '+date(latest.created)+' · '+latest.actor+' · '+states[latest.state]+
        ' · Типов: '+latest.types+' · Карточек: '+latest.scanned+' · Результатов: '+latest.found))
      if(latest.error)summary.append(el('p',latest.error,{className:'error'}))
      if(published&&published.id!==latest.id)summary.append(el('small','Показаны результаты запуска № '+published.id))
    }
    scheduleText()
    status(latest?states[latest.state]:'Аудит ещё не запускался',!!latest?.error)
    if(run.disabled)timer=setTimeout(()=>read(false),2000)
  }
  async function read(force){
    const rev=++generation
    clearTimeout(timer)
    try{
      const result=await api(root+'status')
      if(!box.isConnected||rev!==generation)return
      const fresh=result.published?.id!==data.published?.id
      data=result
      display()
      if(fresh){selection.clear();updateSelection()}
      if(force||fresh)await list(fresh?0:offset)
    }catch(err){if(box.isConnected&&rev===generation)status(err.message,true)}
  }
  display()
  await list()
}
