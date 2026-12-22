const states={
  Ready:'В очереди',Running:'Выполняется',RetryPending:'Ожидает повтора',Verifying:'Проверка',
  RequiresReview:'Требует проверки',Completed:'Завершено',Cancelled:'Отменено',Paused:'Приостановлено',
  Pending:'Ожидает',Applying:'Применение',Conflict:'Конфликт',Skipped:'Пропущено'
}
const active=new Set(['Ready','Running','RetryPending','Verifying'])
const kinds={Manual:'Ручной перенос',Merge:'Идентификация',Consolidate:'Объединение карточек',Mark:'Увольнение',Transfer:'Передача',Invalidate:'Деактуализация',
  Restore:'Восстановление',Substitute:'Замещение',Return:'Возврат назначений'}
const commands={pause:'Пауза',resume:'Продолжить',retry:'Повторить'}
const stateName=row=>states[row.state]||row.state
const date=value=>new Date(value).toLocaleString('ru-RU')
const progress=job=>job.completed+' / '+job.total

export function jobViews({api,el,btn,table,records,status},box,{admin=false,from,back}){
  const scope=admin?'?admin=1':''
  const listPath='jobs'+(admin?scope:'?from='+encodeURIComponent(from))
  let timer,offset=0,query='',filter=''
  box.addEventListener('dispose',()=>clearTimeout(timer),{once:true})
  function screen(message){
    clearTimeout(timer)
    const view=el('div','',{className:'job-view'})
    box.replaceChildren(view)
    status(message)
    return view
  }
  async function list(restore=false){
    const view=screen('Загрузка заданий…')
    const refresh=btn('Обновить',()=>list())
    try{
      const size=30
      const result=await api(listPath+(restore?'':'&'+new URLSearchParams({q:query,state:filter,start:offset,limit:size+1})))
      if(!view.isConnected)return
      const rows=admin?result:result.filter(j=>j.kind==='Manual'&&String(j.from)===from)
      if(restore){
        const current=rows.find(j=>active.has(j.state))||rows.find(j=>['Paused','RequiresReview'].includes(j.state))
        if(current)return show(current.id)
        return back()
      }
      const tools=el('div','',{className:'row'})
      if(back)tools.append(btn('К назначениям',back))
      const search=el('input','',{type:'search',placeholder:'Номер задания, карточка или инициатор',value:query})
      const pick=el('select')
      pick.add(new Option('Все статусы',''))
      for(const [key,value] of Object.entries(states).slice(0,8))pick.add(new Option(value,key,false,key===filter))
      function find(){query=search.value;filter=pick.value;offset=0;return list()}
      search.onkeydown=e=>{if(e.key==='Enter')find()}
      pick.onchange=find
      tools.append(search,pick,btn('Найти',find),refresh)
      const grid=el('div','',{className:'records-grid'})
      view.append(el('h2',admin?'Задания робота':'Мои задания · карточка № '+from),tools,
        grid)
      grid.append(rows.length?table(['Задание','Создано','Инициатор','Откуда','Кому','Статус','Выполнено','Конфликты',''],rows.slice(0,size).map(j=>{
          const name=el('div',kinds[j.kind]||j.kind)
          name.append(el('small',j.id))
          return [name,date(j.created),j.actor,j.from,j.to,stateName(j),progress(j),j.conflicts,btn('Открыть',()=>show(j.id))]
        })):el('p','Нет заданий'))
      const pager=el('footer')
      if(offset)pager.append(btn('Назад',()=>{offset-=size;return list()}))
      if(rows.length>size)pager.append(btn('Далее',()=>{offset+=size;return list()}))
      view.append(pager)
      status('Страница '+(1+offset/size))
    }catch(error){
      if(!view.isConnected)return
      status(error.message,true)
      view.append(btn('Повторить загрузку',()=>list(restore)))
    }
  }
  function show(id){
    const path='jobs/'+encodeURIComponent(id)
    const view=screen('Загрузка задания…')
    view.dataset.jobId=id
    const heading=el('h2',admin?'Задание робота':'Перенос ресурсов')
    const summary=el('div'),actions=el('footer'),grid=el('div','',{className:'job-items'})
    view.append(heading,el('small','Задание '+id),summary,actions,grid)
    const again=()=>show(id)
    const toList=btn(admin?'К заданиям':'Мои задания',()=>list())
    let revision=0,previous
    async function reconcile(replan=false){
      clearTimeout(timer)
      revision++
      const url=path+(replan?'/replan':'/reconcile')+scope
      const plan=await api(url,{})
      async function confirmPlan(action){
        if(!confirm(action==='close'?'Отменить неприменённое задание?':replan?
          'Подтвердить новые версии объектов и выполнить оставшиеся операции?':'Подтвердить сверку и продолжить задание?'))return
        await api(url,{token:plan.token,action,confirm:true})
        return again()
      }
      actions.replaceChildren()
      if(replan){
        if(plan.canReplan)actions.append(btn('Применить новый план',()=>confirmPlan('apply'),'primary'))
      }else{
        actions.append(btn(plan.complete?'Подтвердить ручное исправление':'Продолжить',()=>confirmPlan('continue'),'primary'))
        if(plan.canReplan)actions.append(btn('Перестроить план',()=>reconcile(true)))
        if(plan.cancel)actions.append(btn('Отменить неприменённое',()=>confirmPlan('close')))
      }
      actions.append(btn('Назад',again))
      status(plan.problem||(!plan.canReplan?'Есть изменённые назначения. Требуется ручная сверка.':
        replan?'Новый план по исходному списку':'Сверка результата'),!!plan.problem||!plan.canReplan)
      grid.replaceChildren(table(['Объект','Операция','Было','Сейчас','Ожидается','Совпадает'],plan.rows.map(r=>[
        r.className+' №'+r.cardId+' · '+r.version,[r.action,r.domain,r.domain&&r.originalId,r.relationId].filter(Boolean).join(' · '),
        JSON.stringify(r.before),JSON.stringify(r.current),JSON.stringify(r.expected),r.done?'Да':'Нет'
      ])))
    }

    function failure(error){
      status(error.message,true)
      actions.replaceChildren(btn('Обновить задание',again),toList)
    }
    async function command(action){
      if(action!=='pause'&&!confirm(commands[action]+' обработку задания '+id+'? Робот сможет изменить данные в CMDBuild.'))return
      ++revision
      clearTimeout(timer)
      actions.replaceChildren()
      status('Отправка команды…')
      try{
        await api(path+'/'+action+scope,{})
        if(view.isConnected)again()
      }catch(error){if(view.isConnected)failure(error)}
    }
    function render(job,items){
      const running=active.has(job.state)
      const warning=job.state==='RequiresReview'||job.conflicts>0||!!job.error
      view.dataset.state=job.state
      if(!admin&&!running&&job.state!=='Paused')heading.textContent='Результат переноса'
      summary.replaceChildren(el('p',[kinds[job.kind]||job.kind,date(job.created),job.actor].filter(Boolean).join(' · ')))
      if(job.from||job.to)summary.append(el('p','Откуда: '+(job.from||'—')+' · Кому: '+(job.to||'—')))
      const bar=el('progress','',{max:Math.max(1,job.total),value:job.completed})
      bar.setAttribute('aria-label','Выполнено')
      summary.append(el('strong',stateName(job)+' · Выполнено: '+progress(job)+' · Конфликты: '+job.conflicts),bar)
      if(job.error)summary.append(el('p',job.error,{className:'error'}))
      if(running&&!admin)summary.append(el('p','Робот продолжит перенос после закрытия окна.'))
      if(!admin&&['Paused','RequiresReview'].includes(job.state))summary.append(el('p','Для продолжения обратитесь к администратору K2.'))
      if(previous!==job.state){
        actions.replaceChildren()
        if(admin){
          if(['Paused','RequiresReview','RetryPending'].includes(job.state))actions.append(btn('Сверить результат',()=>reconcile()))
          if(running)actions.append(btn(commands.pause,()=>command('pause')))
          if(job.state==='Paused')actions.append(btn(commands.resume,()=>command('resume'),'primary'))
          if(['RequiresReview','RetryPending'].includes(job.state))actions.append(btn(commands.retry,()=>command('retry'),'primary'))
        }
        if(!running)actions.append(btn('Обновить задание',again))
        if(back&&['Cancelled','Completed'].includes(job.state))actions.append(btn('Обновить список',back))
        actions.append(toList)
        previous=job.state
      }
      grid.replaceChildren(items.length?table(['Объект','Домен','Статус','Попытки','Ошибка'],items.map(item=>{
        const name=el('div',item.name)
        name.append(el('small',item.id))
        return [name,item.domain,stateName(item),item.attempts,item.error]
      })):el('p','Нет элементов задания'))
      status(stateName(job)+' · '+progress(job),warning)
      if(running)timer=setTimeout(read,2000)
    }
    async function read(){
      if(!view.isConnected)return
      const rev=revision
      try{
        const job=await api(path+scope)
        if(!view.isConnected||rev!==revision)return
        const items=await api(path+'/items'+scope)
        if(view.isConnected&&rev===revision)render(job,items)
      }catch(error){if(view.isConnected&&rev===revision)failure(error)}
    }
    return read()
  }
  return {list,show}
}
