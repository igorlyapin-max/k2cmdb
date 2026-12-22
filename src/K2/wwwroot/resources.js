import {jobViews} from './jobs.js'

export async function transfer(ui){
  const {ctx,api,el,btn,table,status,detail,classes}=ui
  document.body.className='bound comparing transfer'
  detail.setAttribute('aria-label','Перепривязка ресурсов')
  document.getElementById('browse').hidden=true
  document.getElementById('type').hidden=true
  document.getElementById('heading').parentElement.hidden=true
  if(!ctx.id||ctx.className!==classes.Person||ctx.dirty)throw Error('Сначала сохраните карточку физлица')
  const from=String(ctx.id)
  const jobs=jobViews(ui,detail,{from,back:load})
  const caption=p=>[p.name,'№ '+p.id,p.code].filter(Boolean).join(' · ')
  const cell=(name,note)=>{const d=el('div',name);d.append(el('small',note));return d}
  const columns=['Ресурс','Назначение','Тип','Состояние']
  const cells=r=>[cell(r.name||'№ '+r.cardId,r.className+' · № '+r.cardId),cell(r.label,r.domain),
    r.reference?'Reference':'Domain',el('span',r.blocked||'Доступно',{className:r.blocked?'warning':''})]
  async function load(){
    const loading=el('div')
    detail.replaceChildren(loading)
    status('Проверка связей…')
    let data
    try{data=await api('resources/list',{from})}
    catch(error){
      loading.append(btn('Обновить список',load),btn('Мои задания',()=>jobs.list()))
      status(error.message,true)
      return
    }
    const rows=data.rows
    const source=el('h2','Откуда: '+caption(data.from))
    const pick=el('div')
    const form=el('form')
    const input=el('input','',{type:'search',placeholder:'ФИО, код или номер карточки',maxLength:512})
    input.setAttribute('aria-label','Получатель')
    form.append(input,el('button','Найти'))
    const matches=el('div','',{className:'candidates'})
    const to=el('div')
    const all=el('input','',{type:'checkbox',title:'Выбрать все доступные'})
    const count=el('span')
    let recipient,seq=0,timer,revision=0,checking=false
    const checks=rows.map(r=>el('input','',{type:'checkbox',disabled:!!r.blocked,title:r.name+' · '+r.label}))
    const selected=()=>rows.filter((r,i)=>checks[i].checked).map(r=>r.id)
    const grid=table([all,...columns],rows.map((r,i)=>[checks[i],...cells(r)]))
    const foot=el('footer')
    const next=btn('Проверить перенос',async()=>{
      const selection=selected(),target=recipient,rev=revision
      if(checking||!selection.length||!target)return
      checking=true
      let plan
      try{plan=await api('resources/preview',{from,to:target.id,selected:selection})}
      catch(err){if(rev===revision&&grid.isConnected)throw err;return}
      finally{checking=false}
      if(rev!==revision||!grid.isConnected)return
      const back=btn('Назад',draw)
      const n=plan.rows.filter(r=>!r.blocked).length
      const confirm=btn('Перепривязать ('+n+')',async()=>{
        if(!window.confirm('Перенести назначения на карточку № '+plan.to.id+'? Робот выполнит перенос независимо от сохранения формы и закрытия окна.'))return
        back.disabled=true
        status('Создание задания…')
        try{
          const {id}=await api('resources/apply',{token:plan.token})
          await jobs.show(id)
        }catch(error){
          actions.replaceChildren(btn('Проверить задания',()=>jobs.list()))
          status(error.message+'. Перед повтором проверьте задания.',true)
        }
      },'primary')
      confirm.disabled=!plan.token
      const actions=el('footer')
      actions.append(back,confirm)
      detail.replaceChildren(el('h2','Откуда: '+caption(plan.from)),el('h3','Кому: '+caption(plan.to)),table(columns,plan.rows.map(cells)),actions)
      status('К переносу: '+n+' · Пропущено: '+(selection.length-n))
    },'primary',refresh)
    function update(){
      revision++
      refresh()
    }
    function refresh(){
      const n=selected().length,available=checks.filter(x=>!x.disabled).length
      all.disabled=!available;all.checked=n>0&&n===available;all.indeterminate=n>0&&n<available
      count.textContent='Выбрано: '+n+' из '+available
      next.disabled=checking||!n||!recipient
    }
    all.onchange=()=>{for(const c of checks)c.checked=all.checked&&!c.disabled;update()}
    for(const c of checks)c.onchange=update
    function search(){
      clearTimeout(timer)
      const rev=++seq,term=input.value.trim()
      matches.replaceChildren()
      if(!term)return
      timer=setTimeout(async()=>{
        if(!form.isConnected)return
        let targets
        try{targets=await api('resources/targets',{from,term})}
        catch(error){
          if(rev===seq&&form.isConnected)status(error.message,true)
          return
        }
        if(rev!==seq||!form.isConnected)return
        matches.replaceChildren(...targets.map(t=>btn(caption(t),()=>{
          recipient=t
          form.hidden=true
          matches.replaceChildren()
          to.className='destination'
          to.replaceChildren(el('strong',caption(t)+' '),btn('Изменить',()=>{
            recipient=null;form.hidden=false;to.replaceChildren();to.className='';input.focus();search();update()
          }))
          update()
        })))
        if(!targets.length)matches.textContent='Нет подходящих получателей'
      },300)
    }
    input.oninput=search
    form.onsubmit=e=>{e.preventDefault();search()}
    pick.append(el('h3','Кому'),form,matches,to)
    foot.append(count,next,btn('Мои задания',()=>jobs.list()))
    function draw(){
      detail.replaceChildren(source,pick,grid,foot)
      status('Назначения: '+rows.length)
      update()
    }
    if(!rows.length){
      detail.replaceChildren(source,btn('Обновить список',load),btn('Мои задания',()=>jobs.list()))
      status('Нет ресурсов по настроенным классам и доменам')
    }else draw()
  }
  await jobs.list(true)
}
