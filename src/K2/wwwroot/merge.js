import {jobViews} from './jobs.js'

const actions={Move:'Перенести связь',Remove:'Убрать повтор',Reference:'Изменить ссылку',
  Primary:'Основная карточка',Archive:'Деактуализировать',Release:'Освободить ключ или ссылку'}
export async function merge(ui){
  const {api,el,btn,choices,label,table,detail:box,changed,leave,status,writing}=ui
  const classes=await api('merge/classes')
  if(!Object.keys(classes).length)throw Error('Сначала подключите кадровые классы')
  const cls=choices(classes,ui.className)
  const selected=new Map(ui.ids.map(id=>[String(id),'№'+id]))
  const term=el('input','',{type:'search',placeholder:'ФИО, название, код или номер'})
  const row=el('div','',{className:'row'}),results=el('div'),members=el('div'),editor=el('div')
  let primary='',rev=0,fields={},links={}
  const cancel=el('input','',{type:'checkbox'}),restore=el('input','',{type:'checkbox'})
  const grid=t=>{const div=el('div','',{className:'records-grid'});div.append(t);return div}
  function reset(){
    fields={};links={};editor.replaceChildren();cancel.checked=false;restore.checked=false
  }
  async function find(){
    const n=++rev
    const rows=await api('merge/search',{className:cls.value,term:term.value})
    if(n!==rev)return
    results.replaceChildren(rows.length?grid(table(['№','Карточка','Ключ HR',''],rows.map(c=>{
      const add=btn('Добавить',()=>{
        selected.set(c.id,c.name)
        add.disabled=true
        reset();draw();changed()
      },'',()=>add.disabled=selected.has(c.id))
      add.disabled=selected.has(c.id)
      return [c.id,c.name+(c.excluded?' (ручное управление)':''),c.hr,add]
    }))):el('p','Карточки не найдены'))
  }
  function draw(){
    const ids=[...selected.keys()]
    if(!selected.has(primary))primary=ids[0]||''
    members.replaceChildren(el('h3','Основная карточка и дубликаты'))
    for(const [id,name] of selected){
      const line=el('div','',{className:'row'})
      const radio=el('input','',{type:'radio',name:'primary',checked:id===primary})
      radio.onchange=()=>{primary=id;reset();changed()}
      line.append(label('№'+id+' · '+name,radio),btn('Убрать',()=>{
        selected.delete(id);results.replaceChildren();reset();draw();changed()
      }))
      members.append(line)
    }
    const compare=btn('Сравнить',preview,'primary')
    compare.disabled=selected.size<2
    members.append(compare)
  }
  function preview(){
    return writing(box,async()=>{
      const ids=[...selected.keys()].sort()
      editor.replaceChildren()
      results.replaceChildren()
      rev++
      const data=await api('merge/preview',{className:cls.value,ids,primary,fields,links,
        cancelWaiting:cancel.checked,confirmExcluded:restore.checked})
      const send=btn('Подтвердить объединение',()=>writing(box,async()=>{
        if(!confirm('Перенести связи на №'+primary+' и деактуализировать дубликаты?'))return
        const job=await api('merge/apply',{token:data.token,confirm:true})
        leave()
        await jobViews(ui,box,{admin:true}).show(job.id)
      }),'primary')
      send.disabled=!data.token
      const invalidate=()=>{changed();send.disabled=true;status('Повторите проверку после изменений')}
      cancel.onchange=restore.onchange=invalidate
      const matrix=data.fields.map(f=>{
        const select=choices({'':'Выберите',...Object.fromEntries(ids.map((id,i)=>[id,'№'+id+' · '+(f.values[i]||'Пусто')]))},
          f.conflict?'':f.selected)
        select.setAttribute('aria-label',f.label)
        select.onchange=()=>{fields[f.name]=select.value;invalidate()}
        return [f.label,...f.values,select]
      })
      editor.append(el('h3','Значения атрибутов'),grid(table(['Поле',...ids.map(id=>'№'+id),'Сохранить'],matrix)))
      for(const link of data.links){
        const select=choices({'':'Выберите',...Object.fromEntries(link.options.map(o=>
          [o.id,'№'+o.owner+' · '+JSON.stringify(o.attributes)]))},links[link.edge]||'')
        select.onchange=()=>{links[link.edge]=select.value;invalidate()}
        editor.append(label(link.edge,select))
      }
      if(data.cancel?.length)editor.append(label('Прекратить ожидание после увольнения',cancel))
      if(restore.checked||data.issues.some(t=>t.includes('исключённой')))editor.append(label('Подтвердить обработку исключённых карточек',restore))
      editor.append(el('h3','План изменений'),grid(table(['Операция','Объект','Связь','Значения'],
        data.steps.map(s=>[actions[s.action],s.className+' №'+s.cardId,s.domain||s.reference,JSON.stringify(s.patch)]))))
      for(const issue of data.issues)editor.append(el('p',issue,{className:'error'}))
      for(const warning of data.warnings)editor.append(el('p',warning,{className:'warning'}))
      const footer=el('footer')
      footer.append(btn('Проверить повторно',preview),send)
      editor.append(footer)
      status('Операций: '+data.steps.length+' · Препятствий: '+data.issues.length,!!data.issues.length)
    })
  }
  cls.onchange=()=>{rev++;results.replaceChildren();selected.clear();reset();draw();leave()}
  term.onkeydown=e=>{if(e.key==='Enter')find()}
  row.append(label('Класс',cls),label('Поиск карточек',term),btn('Найти',find))
  box.append(el('h2','Объединение карточек'),row,results,members,editor)
  draw();status('')
  if(selected.size>=2)await preview()
}
