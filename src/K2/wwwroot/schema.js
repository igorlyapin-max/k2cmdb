const names={class:'Класс',attribute:'Атрибут',domain:'Домен',component:'Компонент',widget:'Виджет',settings:'Настройки',config:'Конфигурация'}
const states={create:'Создать',update:'Обновить',ready:'Готово',conflict:'Конфликт',running:'Выполняется',failed:'Ошибка',done:'Завершено'}
const modes={none:'Не использовать',existing:'Выбрать существующий',create:'Создать новый'}
const date=value=>new Date(value).toLocaleString('ru-RU')

export function schemaPages({api,el,btn,choices,table,status,label,fold,changed,saved,open}){
  const input=(value='',placeholder='')=>el('input','',{value,placeholder})
  const row=(...items)=>{
    const div=el('div','',{className:'row'});div.append(...items);return div
  }
  function showRun(result){
    const view=fold(date(result.started)+' · '+result.actor+' · '+states[result.state]+' · '+result.completed.length+'/'+result.total)
    if(result.error)view.append(el('p',result.error,{className:'warning'}))
    if(result.current)view.append(el('p',result.current))
    view.append(...result.completed.map(item=>el('div',item)))
    return view
  }
  async function history(box){
    const runs=await api('schema/deployments')
    if(!box.isConnected)return
    status('Запусков: '+runs.length)
    box.append(el('h2','Журнал развёртываний'),...runs.map(showRun))
  }
  async function setup(box){
    const catalog=await api('schema/catalog')
    const config=catalog.config
    if(!box.isConnected)return
    const {types,classes,domains,keys}=catalog
    const ids=new Set(classes.map(c=>c.name))
    const initial=structuredClone(config.entities)
    const editing=el('fieldset'),entities=el('div'),links=fold('Домены связей'),business=fold('Связанные бизнес-объекты')
    const result=el('div'),advanced=fold('Компоненты интерфейса')
    const replace=el('input','',{type:'checkbox'})
    const classModes={},linkModes={},cache=new Map()
    let revision=0
    function invalidate(){
      revision++;changed()
      result.replaceChildren()
      status('Изменения не применены')
    }
    editing.oninput=invalidate
    function lookup(list,value,title){
      const control=input(value,'Поиск по имени или описанию')
      const listBox=el('datalist','',{id:'list-'+crypto.randomUUID()})
      for(const item of list)listBox.append(el('option',item.label||item.name,{value:item.name}))
      control.setAttribute('list',listBox.id)
      const l=label(title,control)
      l.append(listBox)
      return [l,control]
    }
    function marks(cls,obj){
      const group=fold('Неактуальность: '+obj.flag+' / '+obj.reason)
      group.ontoggle=async()=>{
        if(!group.open||group.children.length>1)return
        if(ids.has(cls)&&!cache.has(cls))cache.set(cls,await api('schema/fields/'+encodeURIComponent(cls)))
        for(const [key,title,type] of [['flag','Признак','boolean'],['reason','Причина','text']]){
          const [l,c]=lookup((cache.get(cls)||[]).filter(a=>a.type===type),obj[key],title+' · '+type)
          c.oninput=()=>{obj[key]=c.value.trim();group.firstChild.textContent='Неактуальность: '+obj.flag+' / '+obj.reason}
          group.append(l)
        }
      }
      return group
    }
    function drawLinks(){
      links.replaceChildren(el('summary','Домены связей'))
      for(const [type,e] of Object.entries(config.entities)){
        for(const target of Object.keys(types[type].links)){
          const key=type+':'+target
          if(!config.entities[target]){delete e.links[target];delete linkModes[key];continue}
          const mode=choices(modes,linkModes[key]||(e.links[target]?'existing':'none'))
          const line=row(label(types[type].label+' → '+types[target].label,mode))
          mode.onchange=()=>{
            linkModes[key]=mode.value
            if(mode.value==='none')delete e.links[target]
            else e.links[target]=mode.value==='existing'?initial[type]?.links[target]||'':'K2'+type+'To'+target
            drawLinks()
          }
          if(mode.value!=='none'){
            const [l,c]=lookup(mode.value==='existing'?domains:[],e.links[target],'Домен CMDBuild')
            c.oninput=()=>e.links[target]=c.value.trim()
            line.append(l)
          }
          links.append(line)
        }
      }
      links.hidden=links.children.length===1
    }
    function drawEntities(){
      entities.replaceChildren()
      for(const [type,spec] of Object.entries(types)){
        const e=config.entities[type]
        const mode=choices(modes,classModes[type]||(e?'existing':'none'))
        const title=el('div','',{className:'entity-title'})
        title.append(el('strong',spec.label),el('small',keys[type]))
        const line=el('div','',{className:'entity'})
        mode.setAttribute('aria-label',spec.label)
        line.append(title,mode)
        mode.onchange=()=>{
          classModes[type]=mode.value
          if(mode.value==='none')delete config.entities[type]
          else{
            const create=mode.value==='create'
            const cls=create?'K2'+type:initial[type]?.className||catalog.published[type]||''
            config.entities[type]=!create&&initial[type]?structuredClone(initial[type]):
              {className:cls,label:spec.label,flag:'IsInactive',reason:'InactiveReason',links:{}}
          }
          drawEntities()
        }
        if(e){
          const create=mode.value==='create'
          const [l,c]=lookup(create?[]:classes,e.className,create?'Техническое имя':'Класс CMDBuild')
          const fields=el('div')
          fields.append(l)
          if(create){
            const caption=input(e.label)
            caption.oninput=()=>e.label=caption.value.trim()
            fields.append(label('Наименование',caption))
          }
          c.oninput=()=>{
            e.className=c.value.trim()
            if(!create){
              e.label=classes.find(x=>x.name===e.className)?.label||spec.label
              e.full=initial[type]?.className===e.className&&!!initial[type]?.full
            }
            fields.querySelector('details').replaceWith(marks(e.className,e))
          }
          fields.append(marks(e.className,e))
          line.append(fields)
        }
        entities.append(line)
      }
      drawLinks()
    }
    function drawBusiness(){
      business.replaceChildren(el('summary','Связанные бизнес-объекты · '+Object.keys(config.business).length))
      for(const [name,b] of Object.entries(config.business)){
        const entry=marks(name,b)
        business.append(row(el('strong',name),btn('Исключить',()=>{
          delete config.business[name];invalidate();drawBusiness()
        })),entry)
      }
      const [l,c]=lookup(classes,'','Класс CMDBuild')
      business.append(row(l,btn('Добавить класс',()=>{
        if(!ids.has(c.value)||Object.hasOwn(config.business,c.value))throw Error('Выберите другой существующий класс')
        config.business[c.value]={flag:'IsInactive',reason:'InactiveReason'}
        invalidate();drawBusiness()
      })))
    }
    function request(){
      const createClasses=[],createDomains=[]
      for(const [type,e] of Object.entries(config.entities)){
        if(classModes[type]==='create')createClasses.push(e.className)
        else if(!ids.has(e.className))throw Error('Выберите класс: '+types[type].label)
        for(const [target,name] of Object.entries(e.links)){
          if(linkModes[type+':'+target]==='create')createDomains.push(name)
          else if(!domains.some(d=>d.name===name))throw Error('Выберите домен: '+types[type].label+' → '+types[target].label)
        }
      }
      return {config,createClasses,createDomains,replaceComponents:replace.checked}
    }
    async function preview(){
      result.replaceChildren()
      const data=request(),rev=revision
      status('Проверка схемы…')
      const plan=await api('schema/preview',data)
      if(rev!==revision||!box.isConnected)return
      const ready=plan.steps.filter(s=>s.state==='ready'),pending=plan.steps.filter(s=>s.state!=='ready')
      const render=steps=>table(['Объект','Имя','Действие','Описание'],steps.map(s=>[names[s.kind],s.target,el('strong',states[s.state],{className:'step-'+s.state}),s.note]))
      const unchanged=fold('Без изменений · '+ready.length)
      unchanged.append(render(ready))
      const counts=Object.keys(names).map(k=>[k,pending.filter(s=>s.kind===k&&s.state!=='conflict').length])
        .filter(([,n])=>n).map(([k,n])=>names[k]+': '+n).join(' · ')
      status(plan.blocked?'Устраните конфликты схемы':plan.id?'Схема проверена':'Изменения не требуются',plan.blocked)
      if(!plan.id&&!plan.blocked)saved()
      result.append(el('h3','Результат проверки'))
      if(pending.length)result.append(el('p',counts),render(pending))
      result.append(unchanged)
      if(plan.id)result.append(btn('Развернуть схему',async()=>{
        if(!confirm('Применить изменения в CMDBuild?\n'+counts))return
        if(replace.checked&&!confirm('Заменить существующие компоненты K2Import и K2Mapping?'))return
        editing.disabled=true
        const bar=el('progress','',{max:pending.length,value:0})
        result.replaceChildren(bar)
        status('Применение схемы…')
        let polling=false
        const timer=setInterval(async()=>{
          if(polling||!box.isConnected)return
          polling=true
          try{
            const p=await api('schema/deployments/'+plan.id)
            if(bar.isConnected){bar.value=p.completed.length;status(p.current+' · '+bar.value+' / '+p.total)}
          }catch{/* The apply response reports the final status. */}finally{polling=false}
        },1200)
        try{
          const run=await api('schema/apply',{id:plan.id,confirmReplace:replace.checked})
          if(!box.isConnected)return
          const report=showRun(run)
          report.open=run.state==='failed'
          result.replaceChildren(report)
          if(run.state==='done'){
            saved()
            result.append(btn('Открыть маппинг',()=>open('Маппинг')))
            replace.checked=false
          }
          status(run.error||'Схема развёрнута',!!run.error)
        }finally{clearInterval(timer);editing.disabled=false;bar.remove()}
      },'primary'))
      result.scrollIntoView({block:'start'})
    }
    drawEntities();drawBusiness()
    advanced.append(label('Обновить установленные компоненты',replace))
    editing.append(entities,links,business,advanced,btn('Проверить схему',preview,'primary'))
    box.append(el('h2','Развёртывание схемы'),editing,result)
    status('Схема v'+catalog.version+' · подключено: '+Object.keys(config.entities).length)
  }
  return {setup,history}
}
