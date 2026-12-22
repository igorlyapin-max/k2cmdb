import {access} from './access.js'
import {schemaPages} from './schema.js'
import {identityPage} from './identity.js'
import {operations} from './operations.js'
import {audit} from './audit.js'

const labels={Always:'Всегда',OnCreate:'При создании',IfTargetEmpty:'Если поле пустое',IfSourceNotEmpty:'Если источник заполнен',ManualOnly:'Только вручную',Ignore:'Игнорировать',
  copy:'Без изменений',trim:'Обрезать пробелы',lower:'Строчные',upper:'Прописные',constant:'Константа',concat:'Объединить',template:'Шаблон',date:'Дата',number:'Число',enum:'Перечисление',lookup:'Справочник',reference:'Ссылка'}
const options=arr=>Object.fromEntries(arr.map(x=>[x,labels[x]||x]))
export async function setup(ui){
  const {api,el,btn,table,choices,status,type,detail}=ui
  const menu=document.getElementById('menu')
  document.getElementById('heading').textContent='Кадровая интеграция'
  detail.setAttribute('aria-label','Администрирование')
  type.hidden=true
  const input=value=>el('input','',{value})
  const check=checked=>el('input','',{type:'checkbox',checked})
  function label(text,field){
    const l=el('label',text)
    l.append(field)
    return l
  }
  function fold(title){
    const d=el('details');d.append(el('summary',title));return d
  }
  function icon(char,title,action){
    const b=btn(char,action,'tool')
    b.title=title;b.setAttribute('aria-label',title)
    return b
  }
  let dirty=false,currentType='',page
  function guard(){return !dirty||confirm('Отменить несохранённые изменения?')}
  function leave(){dirty=false}
  window.addEventListener('beforeunload',e=>{if(dirty){e.preventDefault();e.returnValue=true}})
  const auth=await access({...ui,label,fold,leave})
  if(!auth)return
  const {account}=auth
  document.getElementById('context').textContent=auth.identity
  menu.hidden=false
  const nav=el('nav')
  menu.append(nav)
  async function writing(box,action){
    if(box.inert)return
    box.inert=true
    try{return await action()}finally{box.inert=false}
  }
  const adminUi={...ui,label,fold,changed:()=>dirty=true,leave,open,writing}
  const schema=schemaPages({...adminUi,saved:leave})
  const sections={}
  const deploy='Развёртывание схемы'
  const merging='Объединение карточек'
  if(account.admin){
    const startMerge=(className,ids)=>open(merging,{className,ids})
    Object.assign(sections,{
      'Аудит данных':box=>audit({...adminUi,detail:box,startMerge}),
      [merging]:async(box,{className='',ids=[]}={})=>{
        const {merge}=await import('./merge.js')
        if(box.isConnected)await merge({...adminUi,detail:box,className,ids})
      },
      'Идентификация':identityPage(adminUi),...operations(adminUi),
      'Настройки':settings,'Аудит схемы':schema.audit,[deploy]:schema.setup,'Журнал операций':schema.history
    })
  }
  sections['Маппинг']=mapping
  if(account.admin)sections['Авторизация']=auth.settings
  if(auth.provider==='Local')sections['Смена пароля']=auth.change
  const groups={
    'Схема и аудит':['Аудит схемы',deploy,'Журнал операций','Маппинг'],
    'Проверка данных':['Аудит данных',merging,'Идентификация'],
    'Кадровые процессы':['Увольнения','Замещения','Конфликты','Задания','Состояние системы'],
    'Управление':['Настройки','Авторизация','Смена пароля']
  }
  for(const [group,titles] of Object.entries(groups)){
    const available=titles.filter(t=>sections[t])
    if(available.length)nav.append(el('strong',group))
    for(const title of available)nav.append(btn(title,()=>open(title)))
  }
  menu.append(btn('Выйти',async()=>{if(guard())await auth.logout()}))
  async function open(title,args){
    if(!guard())return false
    leave()
    page?.dispatchEvent(new Event('dispose'))
    const box=page=el('div')
    detail.replaceChildren(box)
    for(const b of nav.children)b.setAttribute('aria-current',b.textContent===title?'page':'false')
    type.hidden=true
    status('Загрузка…')
    try{await sections[title](box,args)}
    catch(err){
      if(page===box){
        status(err.message,true)
        box.append(btn('Повторить',()=>open(title,args)))
      }
    }
    return true
  }
  type.onchange=async()=>{if(!await open('Маппинг'))type.value=currentType}
  async function mapping(box){
    const state=await api('mapping/profiles')
    if(!box.isConnected)return
    const {types}=state
    type.replaceChildren(...Object.entries(types).map(([k,s])=>new Option(s.label,k,false,k===type.value)))
    type.hidden=false
    const key=currentType=type.value
    const spec=types[key],profile=state.profiles[key]
    const sources=Object.fromEntries(Object.entries(spec.fields).map(([k,f])=>[k,f.label]))
    const canEdit=account.editor
    let request=0
    async function render(version=profile){
      const rev=++request
      const draft=structuredClone(version)
      draft.version=profile.version
      const attrs=await api('mapping/attributes/'+encodeURIComponent(draft.className))
      if(!box.isConnected||rev!==request)return
      const e=state.entities[key]
      const excluded=[e.flag,e.reason,'IsInactive','InactiveReason',...state.bindings.map(b=>b.name)]
      const eligible=attrs.filter(a=>!excluded.includes(a.name))
      const targets=Object.fromEntries(eligible.map(a=>[a.name,(a.name==='Description'?'Описание':a.label||a.name)+' ('+a.type+')']))
      const mandatory=new Set(eligible.filter(a=>a.mandatory||a.name==='Description').map(a=>a.name))
      draft.links=profile.links
      const system=fold('Служебные атрибуты')
      system.append(table(['Назначение','Атрибут CMDBuild'],[
        ...state.bindings.map(a=>[a.description,a.name]),['Признак неактуальности',e.flag],['Причина неактуальности',e.reason]]))
      box.replaceChildren(el('h2','Маппинг атрибутов'),el('h3','Идентификация объекта'),
        table(['Класс CMDBuild','Ключ HR','Атрибут CMDBuild'],[[draft.className,state.keys[key],'HrExternalId']]),
        system,el('h3','Бизнес-атрибуты'))
      const grid=el('div'),preview=el('div')
      let generation=0
      function invalidate(){generation++;preview.replaceChildren()}
      const visible=new Set(draft.rules.filter(r=>mandatory.has(r.target)))
      function add(target){
        const src=Object.keys(sources).find(k=>spec.fields[k].target===target)||draft.rules[0]?.source||profile.rules[0].source
        const r={source:src,target,transform:'copy',argument:'',mode:'Always',clear:false}
        draft.rules.push(r);visible.add(r)
        dirty=true
      }
      if(canEdit)for(const target of mandatory){
        if(!draft.rules.some(r=>r.target===target)){
          add(target)
          draft.rules.at(-1).source=Object.keys(sources).find(k=>spec.fields[k].target===target)||''
        }
      }
      function row(r){
        const required=mandatory.has(r.target)
        const line=el('div','',{className:'rule'})
        const source=choices(sources,r.source)
        const target=choices({'':'Выберите поле',...targets},r.target)
        target.onfocus=()=>{
          const used=new Set(draft.rules.filter(other=>other!==r).map(other=>other.target))
          for(const option of target.options)option.disabled=!!option.value&&used.has(option.value)
        }
        target.disabled=required
        const optionsBox=el('div','',{className:'options',hidden:true})
        const mode=choices(options(state.modes),r.mode),transform=choices(options(state.transforms),r.transform)
        const argument=input(r.argument),clear=check(r.clear)
        const parameter=label('Параметр',argument)
        function refresh(){parameter.hidden=!['constant','concat','template','enum','lookup','reference'].includes(r.transform)}
        refresh()
        optionsBox.append(label('Обновление',mode),label('Преобразование',transform),parameter,label('Очищать',clear))
        for(const [k,c] of Object.entries({source,target,mode,transform,argument,clear})){
          if(c===source&&!r.source)c.prepend(new Option('Выберите источник','',false,true))
          if(c.tagName==='SELECT'&&!Array.from(c.options).some(o=>o.value===r[k]))c.selectedIndex=-1
          c.oninput=()=>{r[k]=c===clear?c.checked:c.value;refresh()}
          if(!canEdit)c.disabled=true
        }
        const tools=el('div','',{className:'row'})
        tools.append(icon('\uf1de','Параметры поля',b=>{
          optionsBox.hidden=!optionsBox.hidden;b.setAttribute('aria-expanded',String(!optionsBox.hidden))
        }))
        if(canEdit&&!required)tools.append(icon('\uf2ed','Удалить поле',()=>{
          draft.rules.splice(draft.rules.indexOf(r),1);dirty=true;invalidate();draw()
        }))
        line.append(label('Источник',source),label('Атрибут CMDBuild',target),tools,optionsBox)
        return line
      }
      const extra=fold('')
      function draw(){
        const optional=draft.rules.filter(r=>!visible.has(r))
        grid.replaceChildren(...draft.rules.filter(r=>visible.has(r)).map(row))
        if(canEdit)grid.append(btn('Добавить поле',()=>{
          add('');invalidate();draw();grid.querySelector('.rule:last-of-type select')?.focus()
        }))
        if(optional.length){
          extra.replaceChildren(el('summary','Дополнительные поля · '+optional.length),...optional.map(row))
          grid.append(extra)
        }
      }
      draw()
      box.append(grid)
      if(Object.keys(spec.links).length){
        const links=fold('Домены зависимостей · '+Object.keys(draft.links).length)
        links.append(table(['Объект','Домен'],Object.entries(draft.links).map(([k,v])=>[types[k].label,v])))
        box.append(links)
      }
      const foot=el('footer'),id=input('')
      id.placeholder='Кадровый код'
      const ensure=()=>{if(draft.rules.some(r=>!r.source||!r.target))throw Error('Выберите источник и поле назначения')}
      if(canEdit){
        foot.append(btn('Проверить',async()=>{
          ensure()
          const check=generation
          await api('mapping/validate',draft)
          if(preview.isConnected&&check===generation)status('Профиль прошёл проверку')
        }),btn('Опубликовать',async()=>{
          ensure()
          if(!confirm('Применить ко всем привязанным карточкам этого профиля?'))return
          await writing(box,()=>api('mapping/profiles/'+key,draft,'PUT'))
          if(box.isConnected){leave();await open('Маппинг')}
        },'primary'))
        const test=fold('Предпросмотр')
        test.append(id,btn('Показать',async()=>{
          ensure()
          const check=generation
          const changes=await api('mapping/preview',{type:key,id:id.value,profile:draft})
          if(!preview.isConnected||check!==generation)return
          preview.replaceChildren(table(['Поле','Значение'],Object.entries(changes)))
        }),preview)
        box.append(test)
      }
      const versions=state.versions.filter(p=>p.type===key)
      if(versions.length){
        const history=fold('История версий')
        for(const prev of versions)history.append(btn('Версия '+prev.version,()=>guard()&&writing(box,()=>render(prev))))
        box.append(history)
      }
      box.append(foot)
      dirty=canEdit&&version!==profile
      box.oninput=e=>{if(e.target!==id)dirty=true;invalidate()}
      status(spec.label+' · версия '+draft.version+(version!==profile?' · черновик':''))
    }
    await render()
  }
  async function settings(box){
    const {settings,runs}=await api('sync/status')
    if(!box.isConnected)return
    const fields={Enabled:'Сверка включена',DryRun:'Проверка без записи',ReplacementWaitDays:'Ожидание, дней',
      InactiveFlagFieldName:'Поле неактуальности',InactiveReasonFieldName:'Поле причины',InactiveReasonSeparator:'Разделитель',
      InvalidationClassFilter:'Классы',InvalidationDomainFilter:'Домены деактуализации',TransferDomainFilter:'Домены переноса',EmailEnrichmentEnabled:'Почта из AD'}
    const values={}
    const optional=Object.fromEntries(Object.entries(fields).slice(3))
    const pick=choices({'':'Добавить параметр…',...optional},'')
    const grid=el('div')
    function add(k){
      const toggle=['Enabled','DryRun','EmailEnrichmentEnabled'].includes(k)
      const field=toggle?check(!!settings[k]):input(settings[k]??'')
      if(k==='ReplacementWaitDays')Object.assign(field,{type:'number',min:1,max:3650})
      const row=label(fields[k],field)
      field.oninput=()=>{
        values[k]=toggle?field.checked:k==='ReplacementWaitDays'?Number(field.value):field.value
        if(values[k]===settings[k])delete values[k]
        dirty=Object.keys(values).length>0
        save.disabled=!dirty
      }
      grid.append(row)
    }
    Object.keys(fields).slice(0,3).forEach(add)
    pick.onchange=()=>{
      if(!pick.value)return
      add(pick.value);pick.selectedOptions[0].remove();pick.value=''
      pick.hidden=pick.options.length===1
    }
    const foot=el('footer')
    const save=btn('Сохранить настройки',async()=>{
      if((values.Enabled??settings.Enabled)&&!(values.DryRun??settings.DryRun)&&!confirm('Разрешить изменение карточек роботом?'))return
      await writing(box,()=>api('sync/settings',values,'PUT'))
      if(box.isConnected){leave();await open('Настройки')}
    },'primary')
    save.disabled=true
    foot.append(save,btn('Запустить сверку',async()=>{
      if(dirty)throw Error('Сначала сохраните настройки')
      if(!confirm('Запустить со всеми сохранёнными настройками?'))return
      await api('sync/run',{});if(box.isConnected)await open('Настройки')
    }))
    const journal=fold('Последние запуски')
    journal.append(table(['Время','Карточки','Изменения','Привязки','Конфликты','Риск ложного увольнения','Проверка'],
      runs.reverse().map(x=>[x.time,x.scanned,x.changed,x.identityWrites,x.conflicts,x.warnings,x.dry?'Да':'Нет'])))
    if(runs[0]?.warnings||runs[0]?.infoUnavailable)box.append(el('p','Неполная идентификация: возможны ложные увольнения. Проверьте раздел «Идентификация».',{className:'warning'}))
    box.append(el('h2','Настройки сверки'),grid,pick,foot,journal)
    status(!settings.Enabled?'Сверка выключена':settings.DryRun?'Проверка без записи в управляемые карточки':'Запись разрешена')
  }
  if(account.admin){
    try{if(!(await api('schema/status')).installed&&!page)return open(deploy)}
    catch{/* Mapping may use a service account without a personal CMDBuild session. */}
  }
  if(!page)await open('Маппинг')
}
