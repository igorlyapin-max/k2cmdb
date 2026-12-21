const providers={Local:'Локальный',LDAP:'LDAP',SAML2:'SAML 2.0',OIDC:'OpenID Connect'}
const roles={viewer:'Просмотр',editor:'Редактор',admin:'Администратор'}
const federated=p=>p==='OIDC'||p==='SAML2'

export async function access({api,el,btn,choices,table,status,detail,label,fold,leave}){
  const fragment=location.hash.slice(1)
  if(fragment)history.replaceState(null,'',location.pathname+location.search)
  if(window.opener&&(fragment.startsWith('checked=')||fragment==='signed-in'||fragment==='auth-error')){
    window.opener.postMessage({action:'k2-check',fragment},location.origin)
    window.close()
    return
  }
  const {provider,account}=await api('auth/session')
  const user=()=>el('input','',{required:true,autocomplete:'username',name:'login',maxLength:256})
  const password=(fresh=false)=>el('input','',{type:'password',required:true,autocomplete:fresh?'new-password':'current-password',
    minLength:fresh?12:1,maxLength:fresh?256:1024})
  function form(title,fields,action){
    const box=el('form','',{className:'credentials'})
    const submit=el('button',title,{type:'submit'})
    box.append(...fields,submit)
    box.onsubmit=async e=>{
      e.preventDefault()
      if(submit.disabled)return
      submit.disabled=true
      try{await action()}catch(err){status(err.message,true)}finally{submit.disabled=false}
    }
    return box
  }
  function reload(){leave();location.reload()}
  async function logout(){await api('auth/logout',{});reload()}
  function change(){
    const current=password(),next=password(true),repeat=password(true)
    detail.replaceChildren(el('h2',account.reset?'Смена временного пароля':'Смена пароля'),form('Сменить пароль',[
      label('Текущий пароль',current),label('Новый пароль · от 12 символов',next),label('Повторите пароль',repeat)
    ],async()=>{
      if(next.value!==repeat.value)throw Error('Пароли не совпадают')
      await api('auth/password',{password:current.value,newPassword:next.value})
      reload()
    }))
    if(account.reset)detail.append(btn('Выйти',logout))
    status(account.login+' · '+roles[account.roles[0]])
  }
  if(!account){
    const login=user(),pass=password(),sso=federated(provider)
    let popup
    if(sso)window.addEventListener('message',e=>{
      if(!popup||e.source!==popup||e.origin!==location.origin||e.data?.action!=='k2-check')return
      popup=null
      if(e.data.fragment==='signed-in')reload()
      else status('Вход через провайдера не подтверждён',true)
    })
    detail.replaceChildren(el('h2','Вход в K2'),form(sso?'Войти через '+providers[provider]:'Войти',
      sso?[]:[label('Логин',login),label('Пароль',pass)],async()=>{
        if(sso&&window.parent!==window){
          popup?.close()
          popup=window.open('about:blank','_blank','popup,width=660,height=740')
          if(!popup)throw Error('Браузер заблокировал окно входа')
        }
        try{
          const result=await api('auth/login',sso?{}:{login:login.value,password:pass.value})
          if(result.url)(popup||window).location.assign(result.url)
          else reload()
        }catch(err){popup?.close();throw err}
      }))
    if(fragment==='auth-error')status('Вход не подтверждён. Проверьте настройки провайдера и группы доступа.',true)
    else status('Способ входа: '+providers[provider])
    login.focus()
    return
  }
  if(account.reset){change();return}
  function localUsers(users){
    const section=fold('Локальные пользователи · '+users.length)
    const login=user(),role=choices(roles,'viewer'),pass=password(true)
    section.append(table(['Логин','Роль','Пароль'],users.map(u=>[u.login,roles[u.role],u.reset?'Временный':'Постоянный'])),
      form('Создать или изменить пользователя',[label('Логин',login),label('Роль',role),label('Временный пароль · от 12 символов',pass)],async()=>{
        if(!confirm('Установить временный пароль и роль? Все сессии K2 будут завершены.'))return
        await api('auth/users',{login:login.value,role:role.value,newPassword:pass.value})
        reload()
      }))
    return section
  }
  async function settings(box){
    const {policy,providers:server,users,forceLocal}=await api('auth/settings')
    if(!box.isConnected)return
    status(forceLocal?'Принудительный локальный вход':'Активный вход: '+providers[provider])
    const mode=choices(providers,provider)
    mode.disabled=forceLocal
    const config=el('div'),actions=el('footer')
    box.append(el('h2','Авторизация'),label('Способ входа',mode),config,actions)
    if(provider==='Local')box.append(localUsers(users))
    if(forceLocal)return
    let popup,proof
    const inputs=Object.fromEntries(['admin','editor','viewer'].map(k=>[k,el('textarea','',{rows:2,value:policy[k].join('\n')})]))
    const login=user(),pass=password()
    function draft(){
      const result={provider:mode.value}
      for(const [k,field] of Object.entries(inputs))
        result[k]=mode.value==='Local'?[]:field.value.split('\n').map(g=>g.trim()).filter(Boolean)
      if(mode.value!=='Local'&&!result.admin.length)throw Error('Укажите группу администраторов')
      return result
    }
    const apply=btn('Применить',async()=>{
      if(!confirm('Изменить вход и завершить все сессии K2?'))return
      await api('auth/apply',{policy:draft(),check:proof})
      reload()
    },'primary')
    apply.title='Сначала подтвердите доступ администратора'
    function reset(){
      proof=null;apply.disabled=true;apply.title='Сначала подтвердите доступ администратора'
      popup?.close();popup=null
      status('Активный вход: '+providers[provider])
    }
    function accept(key,verified){
      proof=key;apply.disabled=false;apply.title=''
      status('Доступ администратора подтверждён на 10 минут · '+verified.login+' · '+verified.roles.map(r=>roles[r]).join(', '))
    }
    async function receive(e){
      if(!popup||e.source!==popup||e.origin!==location.origin||e.data?.action!=='k2-check')return
      if(e.data.fragment.startsWith('checked=')){
        const check=e.data.fragment.slice(8)
        const {account}=await api('auth/checked',{check})
        if(e.source===popup&&box.isConnected)accept(check,account)
      }else status('Провайдер не подтвердил права администратора',true)
      if(e.source===popup)popup=null
    }
    box.addEventListener('dispose',()=>{window.removeEventListener('message',receive);popup?.close()})
    window.addEventListener('message',receive)
    config.oninput=reset
    const verify=btn('Проверить вход',async()=>{
      reset()
      const policy=draft(),sso=federated(mode.value)
      if(sso){
        popup=window.open('about:blank','_blank','popup,width=660,height=740')
        if(!popup)throw Error('Браузер заблокировал окно проверки')
      }
      try{
        const result=await api('auth/check',sso?{policy}:{policy,login:login.value,password:pass.value})
        if(!box.isConnected||JSON.stringify(policy)!==JSON.stringify(draft()))return
        if(result.url)popup?.location.assign(result.url)
        else accept(result.check,result.account)
      }catch(err){popup?.close();throw err}
    })
    function draw(){
      reset()
      config.replaceChildren()
      login.value='';pass.value=''
      const key=mode.value
      if(key!=='Local'){
        const details=key==='LDAP'?{'Сервер':server.ldap}:key==='OIDC'?{'Issuer':server.oidc,'Redirect URI':server.callback}:
          {'IdP Entity ID':server.saml2,'ACS':server.acs,'SP Entity ID':server.sp}
        for(const [k,v] of Object.entries(details))config.append(label(k,el('code',v||'Не настроено на сервере')))
        config.append(label('Группы администраторов',inputs.admin))
        for(const field of Object.values(inputs))field.placeholder='Одна группа на строку'
        const other=fold('Группы редакторов и наблюдателей')
        other.append(label('Редакторы',inputs.editor),label('Просмотр',inputs.viewer))
        config.append(other)
      }
      if(!federated(key))config.append(label('Логин администратора',login),label('Пароль',pass))
      actions.replaceChildren(verify,apply)
    }
    mode.onchange=draw
    draw()
  }
  return {account,provider,settings,change,logout,identity:account.login+' · '+roles[account.roles[0]]}
}
