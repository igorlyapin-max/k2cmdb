const sources={'':'Не задан',SAP:'SAP','1C':'1С'}
const states={Conflict:'Конфликт',Incomplete:'Неполные данные',Confirmed:'Подтверждено'}
const method={Auto:'Автоматически',Manual:'Вручную'}
export function identityPage({api,el,btn,choices,table,label,fold,status,open,leave,changed,writing}){
  return async box=>{
    const data=await api('identity')
    if(!box.isConnected)return
    const {entries,coverage,companies}=data
    const conflicts=entries.filter(e=>e.status==='Conflict').length
    const incomplete=entries.filter(e=>e.status==='Incomplete').length
    const lookup=new Map(entries.map(e=>[e.key,e]))
    const cardKeys=new Map(entries.flatMap(e=>e.cards.map(c=>[c.id,c.key])))
    const reload=async()=>{if(box.isConnected){leave();await open('Идентификация')}}
    const draft=new Map()
    const config=fold('Источники по юрлицам')
    const save=btn('Сохранить источники',async()=>{
      if(!draft.size||!confirm('Подтвердить соответствия юрлиц кадровым источникам? Это изменит проверку занятости.'))return
      await writing(box,()=>api('identity/sources',Object.fromEntries(draft),'PUT'))
      await reload()
    },'primary')
    save.disabled=true
    config.append(table(['Код','Юрлицо','Источник'],companies.map(c=>{
      const input=choices(sources,c.source)
      input.setAttribute('aria-label',c.name)
      input.onchange=()=>{
        if(input.value===c.source)draft.delete(c.id)
        else draft.set(c.id,input.value)
        save.disabled=!draft.size
        if(draft.size)changed()
        else leave()
      }
      return [c.id,c.name,input]
    })),save)
    const migrate=btn('Перенести существующие привязки',async()=>{
      if(draft.size)throw Error('Сначала сохраните источники')
      if(!confirm('Записать прямые привязки в SQLite? Карточки физлиц не изменятся.'))return
      const result=await writing(box,()=>api('identity/migrate',{}))
      if(!box.isConnected)return
      await reload()
      status('Записано привязок: '+result.writes)
    })
    box.append(el('h2','Идентификация физлиц'),table(['Источник','Сотрудники','С PhysicalGID','Заполнено'],
      coverage.map(c=>[sources[c.source],c.total,c.filled,Math.round(100*c.filled/c.total)+'%'])),config,migrate)
    if(incomplete||data.infoUnavailable)box.append(el('p',(data.infoUnavailable?'Employee.Info недоступен. ':'')+
      'При неполных данных сверка продолжится по PersonGID. Возможны ложные увольнения.',{className:'warning'}))
    const search=el('input','',{type:'search',placeholder:'PersonGID, PhysicalGID, сотрудник или № карточки'})
    const filter=choices({'':'Все записи',Bound:'Привязанные',...states},conflicts?'Conflict':'')
    const list=el('div','',{className:'identity-list'})
    const pager=el('footer'),editor=el('div','',{className:'identity-editor',hidden:true})
    const tools=el('div','',{className:'row'})
    tools.append(label('Поиск',search),label('Статус',filter))
    box.append(tools,editor,list,pager)
    function edit(e){
      editor.hidden=false
      const number=el('input','',{type:'number',min:1,value:e.cardId||'',placeholder:'Номер карточки'})
      const actions=el('div','',{className:'row'})
      const events=el('div','',{className:'identity-list'})
      const other=el('div')
      const confirmBinding=btn('Подтвердить привязку',async()=>{
        if(draft.size)throw Error('Сначала сохраните источники')
        const id=number.value
        const target=lookup.get(cardKeys.get(id))
        if(!target||target.cards.find(c=>c.id===id)?.excluded)throw Error('Нужна привязанная карточка под управлением робота')
        const duplicates=[...new Set([...e.cards,...target.cards].map(c=>c.id))].filter(x=>x!==id)
        const expected={source:e.group,target:target.group}
        const cases=[...new Map([...e.group.cases,...target.group.cases].map(c=>[c.id,c])).values()]
        if(target.invalid||cases.some(c=>c.status!=='Waiting'))throw Error('Требуется ручной разбор идентификации или увольнения')
        const message='Связать группу '+e.key+' с карточкой № '+id+' ('+target.key+')?'+
          (duplicates.length?'\nДубли № '+duplicates.join(', ')+' будут исключены из управления. Их связи не переносятся.':'')+
          (cases.length?'\nБудут отменены кейсы увольнения:\n'+cases.map(c=>c.id+' ('+c.key+', до '+c.until+')').join('\n')+
            '\nПосле повторного подтверждения увольнения срок ожидания начнётся заново.':'')
        if(!confirm(message))return
        await writing(box,()=>api('identity/confirm',{personGID:e.key,cardId:id,duplicates,expected,cancelWaiting:cases.length>0}))
        await reload()
      },'primary')
      actions.append(label('Основная карточка',number),confirmBinding,btn('Закрыть',()=>editor.hidden=true))
      if(e.invalid){confirmBinding.disabled=true;other.append(el('p',e.pending?
        'Незавершённое объединение. Проверьте раздел «Задания».':
        'Противоречие источника или привязки. Требуется проверка данных.',{className:'Conflict'}))}
      editor.replaceChildren(el('h3',e.key),el('p',[method[e.method]||'Не сохранено',e.confirmedAt&&new Date(e.confirmedAt).toLocaleString('ru-RU')].filter(Boolean).join(' · ')),other,actions,events)
      for(const c of e.cards)other.append(btn('№ '+c.id+' · '+c.key+(c.excluded?' · исключена':''),()=>number.value=c.id))
      for(const employeeGID of e.employees)other.append(btn('События '+employeeGID,async()=>{
        const rows=await api('identity/events',{employeeGID})
        events.replaceChildren(el('h3',employeeGID),rows.length?table(['Действует с','Событие','Отношения','EventID','Метка времени'],
          rows.map(r=>[r.validFrom,r.type,r.relationship,r.eventId,r.timestamp])):el('p','Нет событий'))
      }))
      editor.scrollIntoView({block:'nearest'})
    }
    let offset=0
    function render(){
      editor.hidden=true
      const query=search.value.trim().toLowerCase()
      const matches=entries.filter(e=>(!filter.value||e.status===filter.value||filter.value==='Bound'&&e.cards.length)&&
        (!query||[e.key,e.physical,...e.employees,...e.cards.map(c=>c.id)].some(v=>v.toLowerCase().includes(query))))
      list.replaceChildren(table(['PersonGID','Источник','PhysicalGID','Карточки','Статус',''],matches.slice(offset,offset+30).map(e=>[
        e.key,sources[e.source],e.physical||'Нет',e.cards.map(c=>'№ '+c.id).join(', '),
        el('span',states[e.status],{className:e.status==='Incomplete'?'warning':e.status}),btn('Открыть',()=>edit(e))])))
      pager.replaceChildren(el('span',matches.length?(offset+1)+'–'+Math.min(matches.length,offset+30)+' из '+matches.length:'Совпадений нет'))
      if(offset)pager.append(btn('Назад',()=>{offset-=30;render()}))
      if(matches.length>offset+30)pager.append(btn('Далее',()=>{offset+=30;render()}))
    }
    search.oninput=filter.onchange=()=>{offset=0;render()}
    render()
    status('Конфликты: '+conflicts+' · Неполные данные: '+incomplete,!!conflicts)
  }
}
