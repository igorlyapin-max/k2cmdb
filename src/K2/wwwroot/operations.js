import {jobViews} from './jobs.js'

const states={
  Returned:'Повторный приём',
  Waiting:'Ожидание замены',Transferred:'Передано',Invalidated:'Деактуализировано',Cancelled:'Отменено',
  Manual:'Ручной разбор',Pending:'Ожидает начала',Active:'Действует',Closed:'Завершено',
  Processing:'В обработке',Returning:'Возврат назначений'
}
const state=row=>states[row.CaseStatus]||row.CaseStatus
const reasons={
  DecisionCorrected:'Исправление HR затрагивает выполненное решение',
  InterruptedDecision:'HR изменился во время выполнения задания',
  IncompleteSuccessor:'Не заполнены обязательные поля преемника',
  ConditionalWriteRequired:'Сервер не подтвердил условную запись',
  InvalidBinding:'Некорректная привязка',IdentityConflict:'Неоднозначная идентификация',NotInSnapshot:'Нет в выгрузке',
  MultipleOffboardingCases:'Несколько увольнений',ForeignOffboardingCase:'Увольнение другого физлица',
  MultipleSubstitutions:'Несколько замещений',SubstitutionRequiresReview:'Проверить замещение',
  InterruptedOffboarding:'Обработка увольнения прервана',ReturnAfterDismissal:'Возврат после увольнения',
  InvalidSubstitute:'Недоступный заместитель',AmbiguousPosition:'Неоднозначная должность',
  UnavailableSuccessor:'Недоступный преемник',RelationChanged:'Связь изменилась',RelationConflict:'Конфликт связей',
  Unconfirmed:'Увольнение не подтверждено'
}
const reason=row=>reasons[row.code]||row.code
const date=value=>value?new Date(value).toLocaleString('ru-RU'):''

export function operations(ui){
  const {api,el,btn,records,table,label,fold,status,open,changed,leave}=ui
  function heading(box,title,section){
    const row=el('div','',{className:'row operations-title'})
    row.append(el('h2',title),btn('Обновить',()=>open(section)))
    box.append(row)
  }
  function details(row,extra=[]){
    const more=fold('Подробности')
    const fields=[['Кейс',row.CaseId],['Задание',row.JobId],...extra,['Причина',row.Reason],
      ['Создано',date(row.CreatedAt)],['Обновлено',date(row._beginDate)]]
    for(const [title,value] of fields)if(value)more.append(el('small',title),el('div',value))
    return more
  }
  async function offboarding(box){
    const rows=await api('offboarding')
    if(!box.isConnected)return
    heading(box,'Кейсы увольнения','Увольнения')
    function review(r){
      const more=details(r,[['Задание деактуализации физлица',r.MarkId],['Дата решения',date(r.DecisionAt)],['Преемник',r.Successor]])
      if(!r.Review)return more
      const panel=el('div')
      panel.append(el('p',reasons[r.Review]||r.Review,{className:'error'}),more,btn('Сверить решение',async()=>{
        const path='offboarding/'+encodeURIComponent(r.CaseId)+'/resolve'
        const p=await api(path,{})
        const action=p.code!=='ReturnAfterDismissal'?'Подтвердить разбор без отката бизнес-объектов?':
          'Завершить восстановление с текущими значениями карточки?'
        if(p.resources.length){
          const box=el('div')
          box.append(table(['Ресурс','Домен','Ответственные','Значения'],p.resources.map(x=>[
            x.className+' №'+x.cardId,x.domain,x.links.map(l=>l.owner).join(', '),JSON.stringify(x.fields)
          ])),btn('Завершить ручной разбор',async()=>{
            if(!confirm('Остановить оставшиеся операции без отката выполненных изменений?'))return
            await api(path,{confirm:true,token:p.token})
            await open('Увольнения')
          }))
          panel.replaceChildren(more,box)
          return
        }
        if(!confirm(['Карточка № '+p.cardId,'Последний рабочий день: '+(p.last||'не подтверждён'),
          'Трудоустроен: '+(p.active?'да':'нет'),'Неактуальна: '+(p.inactive?'да':'нет'),p.reason,action].join('\n')))return
        await api(path,{confirm:true,token:p.token})
        await open('Увольнения')
      }))
      return panel
    }
    box.append(records(['Физлицо','Сотрудник','Юрлицо','Штатная единица','Ожидать до','Статус',''],rows,
      r=>[r.PersonGID,r.EmployeeGID,r.LegalEntity,r.PositionGID,r.WaitUntil,state(r),
        review(r)],
      {state,placeholder:'Кейс, физлицо, сотрудник или должность',empty:'Увольнений нет'}))
    status('Увольнения: '+rows.length+' · Ожидают замены: '+rows.filter(r=>r.CaseStatus==='Waiting').length)
  }
  async function substitutions(box){
    const rows=await api('substitutions')
    if(!box.isConnected)return
    const title='Замещения'
    heading(box,'Замещения сотрудников',title)
    const editor=fold('Новое замещение')
    const form=el('form'),fields=el('fieldset','',{className:'substitution-fields'})
    const controls={}
    function field(name,title,type='text'){
      const input=el('input','',{name,type,required:true,maxLength:128})
      controls[name]=input
      fields.append(label(title,input))
      return input
    }
    const original=field('OriginalPersonGID','Замещаемый · PersonGID')
    const substitute=field('SubstitutePersonGID','Заместитель · PersonGID')
    const position=field('PositionGID','Штатная единица · PositionGID')
    const start=field('SubstitutionStartDate','Дата начала','date')
    const end=field('SubstitutionEndDate','Дата окончания','date')
    controls.Reason=el('textarea','',{name:'Reason',rows:2})
    const submit=el('button','Создать замещение',{type:'submit',className:'primary'})
    fields.append(label('Причина',controls.Reason),submit)
    form.append(fields)
    editor.append(form)
    let busy=false
    const hasDraft=()=>Object.values(controls).some(c=>c.value)
    form.oninput=()=>{
      end.min=start.value
      if(hasDraft())changed()
      else leave()
    }
    async function write(path,body){
      busy=fields.disabled=true
      try{
        await api(path,body)
        if(box.isConnected){leave();await open(title)}
      }catch(err){
        if(box.isConnected)status(err.message,true)
      }finally{busy=fields.disabled=false}
    }
    form.onsubmit=async event=>{
      event.preventDefault()
      if(busy)return
      const data=Object.fromEntries(Object.entries(controls).map(([name,c])=>[name,c.value.trim()]))
      if([original,substitute,position].some(c=>!c.value.trim()))return status('Укажите идентификаторы физлиц и штатной единицы',true)
      if(data.OriginalPersonGID===data.SubstitutePersonGID)return status('Выберите другое физлицо для замещения',true)
      if(end.value<start.value)return status('Дата окончания раньше даты начала',true)
      if(confirm('Назначить '+data.SubstitutePersonGID+' вместо '+data.OriginalPersonGID+' на '+data.PositionGID+
        ' с '+start.value+' по '+end.value+'? Робот сможет перенести назначения.'))await write('substitutions',data)
    }
    function cancel(row){
      if(!['Active','Pending'].includes(row.CaseStatus))return ''
      return btn('Прекратить',async()=>{
        if(busy)return
        if(hasDraft())throw Error('Сначала сохраните или очистите новое замещение')
        if(confirm('Прекратить замещение '+row.OriginalPersonGID+' → '+row.SubstitutePersonGID+
          ' на '+row.PositionGID+'? Кейс '+row.CaseId+'.'))await write('substitutions/'+encodeURIComponent(row.CaseId)+'/cancel',{})
      })
    }
    box.append(editor,records(['Замещаемый','Заместитель','Штатная единица','Начало','Окончание','Статус','',''],rows,
      r=>[r.OriginalPersonGID,r.SubstitutePersonGID,r.PositionGID,r.SubstitutionStartDate,r.SubstitutionEndDate,
        state(r),details(r,[['Источник',r.Source]]),cancel(r)],
      {state,placeholder:'Кейс, физлицо или штатная единица',empty:'Замещений нет'}))
    status('Замещения: '+rows.length+' · Действуют: '+rows.filter(r=>r.CaseStatus==='Active').length)
  }
  async function conflicts(box){
    const {conflicts}=await api('sync/status')
    if(!box.isConnected)return
    heading(box,'Конфликты сверки','Конфликты')
    box.append(records(['Карточка','Причина','Код','Запуск'],conflicts,
      r=>[r.id,reason(r),r.code,r.runId],{state:reason,filterTitle:'Причина',placeholder:'Карточка, код или запуск',empty:'Конфликтов сверки нет'}))
    status('Конфликты сверки: '+conflicts.length,conflicts.length>0)
  }
  async function system(box){
    const {storage,settings,runs}=await api('sync/status')
    if(!box.isConnected)return
    heading(box,'Состояние системы','Состояние системы')
    const latest=runs.at(-1)
    box.append(table(['Показатель','Значение'],[
      ['Хранилище SQLite',storage.ready?'Готово':'Не готово'],
      ['Ожидают обработки',storage.pending],['Конфликты',storage.conflicts],
      ['Возраст старейшего задания, с',storage.oldestSeconds??'—'],
      ['Сверка',!settings.Enabled?'Выключена':settings.DryRun?'Проверка без записи':'Запись разрешена'],
      ['Последняя сверка',latest?date(latest.time):'Нет запусков']
    ]),btn('Открыть задания',()=>open('Задания')))
    status(storage.ready?'SQLite: хранилище готово':'SQLite: хранилище не готово',!storage.ready)
  }
  return {'Увольнения':offboarding,'Замещения':substitutions,'Задания':box=>jobViews(ui,box,{admin:true}).list(),
    'Конфликты':conflicts,'Состояние системы':system}
}
