import {createRequire} from 'node:module';
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import {randomBytes} from 'node:crypto';
import catalog from '../src/K2/catalog.json' with {type:'json'};
const {chromium}=createRequire(import.meta.url)('playwright');
const browser=await chromium.launch({executablePath:process.env.CHROME,headless:true});
const context=await browser.newContext({viewport:{width:1440,height:940}});
const p=await context.newPage();
p.on('pageerror',e=>console.log('UI',e.message.slice(0,160)));
p.on('response',r=>{if(r.status()>=400)console.log('HTTP',r.status(),new URL(r.url()).pathname.slice(0,120))});
const url='http://127.0.0.1:5102/cmdbuild/';
const action='Импорт\\синхронизация'
const calls=[]
p.on('request',req=>{
  const path=new URL(req.url()).pathname
  if(/\/k2cmdb\/api\/v1\/(catalog|import)\//.test(path))calls.push(path.split('/').pop())
})
async function visible(node){
  await node.waitFor({state:'visible',timeout:6000})
  const box=await node.boundingBox()
  assert(box&&box.width>8&&box.height>8,'Element must be visible and usable')
}
try{
  await p.goto(url+'ui/');
  await p.waitForTimeout(3500);
  if(await p.locator('input[type=password]:visible').count()){
    await p.locator('input:visible').first().fill(process.env.CMDBUILD_USERNAME);
    await p.locator('input[type=password]:visible').fill(process.env.CMDBUILD_PASSWORD);
    await p.keyboard.press('Enter');
    await p.waitForTimeout(4300);
  }
  await p.goto(url+'ui/#classes/K2TestPerson/cards');
  await p.waitForTimeout(3200);
  if(process.env.K2_SCHEMA_INSTALL==='1'){
    const qa=process.env.K2_TEST_STATE
    assert(/^dist\/auth-smoke-\d+$/.test(qa))
    const initial=await readFile(qa+'/bootstrap-admin-password.txt','utf8')
    const next=randomBytes(24).toString('hex')
    await p.goto(url+'k2cmdb/?admin')
    const call=(path,body)=>p.evaluate(async({path,body})=>{
      const r=await fetch('api/v1/'+path,{method:body?'POST':'GET',headers:{'X-K2':'1','Content-Type':'application/json'},body:JSON.stringify(body)})
      const data=await r.json()
      if(!r.ok)throw Error(data.title+' '+r.status)
      return data
    },{path,body})
    await call('auth/login',{login:'admin',password:initial})
    await call('auth/password',{password:initial,newPassword:next})
    await call('auth/login',{login:'admin',password:next})
    const entities=Object.fromEntries(Object.entries(catalog).map(([type,s])=>[type,{className:'K2Test'+type,
      label:'Тест Кадры: '+s.label,flag:'IsInactive',reason:'InactiveReason',full:true,
      links:Object.fromEntries(Object.keys(s.links).map(t=>[t,'K2'+type+'To'+t]))}]))
    const q={config:{version:1,entities,business:{}},createClasses:[],createDomains:[]}
    const plan=await call('schema/preview',q)
    const changes=plan.steps.filter(x=>x.state!=='ready')
    console.log(changes)
    assert(!plan.blocked)
    assert(changes.every(x=>/^K2Schema(Config|Deployment)(\.(Payload|RecordKey))?$/.test(x.target)&&x.state==='create'))
    if(plan.id){
      const run=await call('schema/apply',{id:plan.id})
      console.log(run.state,run.error,run.completed)
      assert.equal(run.state,'done')
    }
    assert((await call('schema/status')).installed)
    assert(!(await call('schema/preview',q)).id)
    await call('auth/logout',{})
    process.env.K2_ADMIN_PASSWORD=next
    await p.goto(url+'ui/#classes/K2TestPerson/cards')
    await p.waitForTimeout(3500)
  }
  const cards=()=>p.evaluate(async()=> (await (await fetch('/cmdbuild/services/rest/v3/classes/K2TestPerson/cards')).json()).data.length)
  const initial=await cards()
  await p.getByText('Add card Тест Кадры: Физическое лицо',{exact:true}).first().click({timeout:5000});
  await p.waitForTimeout(1500);
  await p.getByText('Кадровая выгрузка',{exact:true}).first().click({timeout:5000});
  await p.waitForTimeout(2300);
  const frame=p.frameLocator('iframe[src="/cmdbuild/k2cmdb/"]');
  const input=frame.locator('#term')
  const apply=frame.getByText(action,{exact:true})
  const row=id=>frame.locator('#results button[data-id="'+id+'"]')
  await visible(input)
  assert(!calls.includes('tree')&&!calls.includes('search')&&!calls.includes('preview'))
  assert.equal(await frame.locator('#unit,#results button').count(),0)
  await input.fill('Ив')
  await p.waitForTimeout(520)
  assert(!calls.includes('search'))
  await input.fill('Иван')
  await frame.locator('#count').getByText(/Показано 20 из/).waitFor({timeout:5000})
  assert.equal(await frame.locator('#results button').count(),20)
  assert.equal(await frame.locator('#detail table').count(),0)
  await input.fill('Иванов Иван')
  await visible(row('F12'))
  await visible(row('F13'))
  assert.equal(await row('F12').locator('.assignment').count(),3)
  assert((await row('F12').innerText()).includes('Дирекция информационных технологий → Департамент инфраструктуры → Отдел эксплуатации'))
  await row('F12').click()
  await visible(apply)
  await visible(frame.locator('.comparison .changed').first())
  await visible(frame.getByText('Идентификатор HR: F12',{exact:true}))
  assert.equal(await frame.locator('#detail input,#detail select,#detail textarea').count(),0)
  assert.equal(await frame.locator('#detail details').count(),0)
  assert(!calls.includes('details'))
  assert.equal(await frame.locator('.comparison tr').count(),7)
  await p.screenshot({path:'dist/cmdb.png'});
  const iframe=p.locator('iframe[src="/cmdbuild/k2cmdb/"]')
  const oldStyle=await iframe.getAttribute('style')
  await iframe.evaluate(el=>el.style.setProperty('width','375px','important'))
  await apply.scrollIntoViewIfNeeded()
  await visible(apply)
  await frame.locator('#results').evaluate(results=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))))
  assert(await row('F12').locator('.result-title').evaluate(title=>{
    const list=document.getElementById('results').getBoundingClientRect()
    const rect=title.getBoundingClientRect()
    return rect.top>=list.top&&rect.bottom<=list.bottom
  }))
  assert(await frame.locator('body').evaluate(body=>[body,...body.querySelectorAll('section,table,button')].every(n=>n.scrollWidth<=n.clientWidth+1)))
  await iframe.screenshot({path:'dist/narrow.png'})
  await iframe.evaluate((el,style)=>el.setAttribute('style',style),oldStyle)
  const previewUrl='**/k2cmdb/api/v1/import/preview'
  await p.route(previewUrl,async route=>{
    const response=await route.fetch()
    const data=await response.json()
    await route.fulfill({response,json:{...data,version:data.version+1}})
  },{times:1})
  await apply.click()
  await frame.getByText(/Данные изменились/).waitFor({timeout:5000})
  await p.route(previewUrl,route=>route.fulfill({status:503,json:{status:503}}),{times:1})
  await apply.click()
  await frame.getByText('Повторить проверку').waitFor({timeout:5000})
  assert.equal(await apply.count(),0)
  assert.equal(await cards(),initial)
  console.log('narrow layout, changed preview and service failure guarded')
  await input.fill('')
  assert.equal(await frame.locator('#results button,#detail table').count(),0)
  await input.fill('семенова')
  await visible(row('F42'))
  await input.fill('0000012')
  await visible(row('F12'))
  const boundId=await p.evaluate(async()=> (await (await fetch('/cmdbuild/services/rest/v3/classes/K2TestPerson/cards')).json()).data.find(c=>c.HrExternalId==='F200')?._id)
  if(boundId){
    await input.fill('F200')
    await visible(row('F200').locator('.Imported'))
    await row('F200').click()
    await visible(apply)
    assert(await apply.isDisabled())
    assert((await frame.locator('#detail a').getAttribute('href')).endsWith('/'+boundId+'/view'))
    await p.screenshot({path:'dist/imported.png'})
    const popup=p.waitForEvent('popup',{timeout:6000})
    await frame.locator('#detail a').click()
    const card=await popup
    await card.getByText('Тестов0200 Анна Петровна',{exact:true}).first().waitFor({timeout:18000})
    await card.close()
  }
  await input.fill('Тестов0001')
  await visible(row('F1'))
  await row('F1').click()
  await visible(apply)
  await apply.click();
  await p.waitForTimeout(700);
  assert(await p.locator('input:visible').evaluateAll(ns=>ns.some(n=>n.value==='F1')))
  assert.equal(await cards(),initial)
  await p.getByText('Cancel',{exact:true}).last().click({timeout:5000})
  await p.waitForTimeout(700)
  assert.equal(await cards(),initial)
  console.log('form populated and cancelled')
  if(process.env.K2_BIND_TEST==='1'){
    const id=await p.evaluate(async()=>{
      const cards=(await (await fetch('/cmdbuild/services/rest/v3/classes/K2TestPerson/cards?limit=10000')).json()).data
      return Array.from({length:10},(_,i)=>'F'+(190-i)).find(k=>!cards.some(c=>c.HrExternalId===k))
    })
    assert(id)
    await p.getByText('Add card Тест Кадры: Физическое лицо',{exact:true}).first().click({timeout:6000})
    await p.getByText('Кадровая выгрузка',{exact:true}).first().click({timeout:6000})
    await input.fill(id)
    await visible(row(id))
    assert.equal(await row(id).getAttribute('data-state'),'New')
    await row(id).click()
    await apply.click()
    await p.getByText('Save and close',{exact:true}).last().click({timeout:5000})
    await p.waitForFunction(async id=>{
      const cards=(await (await fetch('/cmdbuild/services/rest/v3/classes/K2TestPerson/cards?limit=10000')).json()).data
      return cards.some(c=>c.HrExternalId===id&&c.HrEntityType==='Person'&&c.HrMappingProfile==='Person'&&c.HrSyncStatus==='Привязана')
    },id,{timeout:9000,polling:600})
    console.log('persisted Person binding via CMDBuild Save and close',id)
    await p.waitForURL(/\/cards\/\d+\/view/,{timeout:8000})
    await p.goto(url+'ui/#classes/K2TestPerson/cards')
    await p.reload()
    await visible(p.getByText('Add card Тест Кадры: Физическое лицо',{exact:true}).first())
  }
  if(process.env.K2_MANUAL_TEST==='1'){
    const manualId=await p.evaluate(async()=>{
      const path='/cmdbuild/services/rest/v3/classes/K2TestPerson/cards'
      const code='K2-QA-MANUAL'
      const existing=(await (await fetch(path)).json()).data.find(c=>c.Code===code)
      if(existing){
        if(existing.HrExternalId||existing.HrRobotExcluded)throw Error('QA card is no longer an unbound fixture')
        return existing._id
      }
      const res=await fetch(path,{method:'POST',headers:{'Content-Type':'application/json'},
        body:JSON.stringify({Code:code,Description:'Ручная карточка для проверки виджета',LastName:'Ручной ввод'})})
      return (await res.json()).data._id
    })
    await p.goto(url+'ui/#classes/K2TestPerson/cards/'+manualId+'/edit')
    await p.getByText('Кадровая выгрузка',{exact:true}).first().click({timeout:7000})
    await visible(input)
    await input.fill('Семенова')
    await row('F42').click({timeout:5000})
    await visible(apply)
    assert((await frame.locator('.comparison').innerText()).includes('Ручной ввод'))
    await apply.click()
    await p.locator('iframe[src="/cmdbuild/k2cmdb/"]').waitFor({state:'hidden',timeout:5000})
    assert(await p.locator('input:visible').evaluateAll(ns=>ns.some(n=>n.value==='F42')&&ns.some(n=>n.value==='Семёнова')))
    await p.getByText('Cancel',{exact:true}).last().click({timeout:5000})
    const unbound=await p.evaluate(async id=>
      !(await (await fetch('/cmdbuild/services/rest/v3/classes/K2TestPerson/cards/'+id)).json()).data.HrExternalId,manualId)
    assert(unbound)
    console.log('manual card filled without saving the binding')
    await p.waitForTimeout(1200)
  }
  if(boundId){
    const searches=calls.filter(x=>x==='search').length
    await p.goto(url+'ui/#classes/K2TestPerson/cards/'+boundId+'/edit')
    await p.locator('.x-window:visible').getByText('Кадровая выгрузка',{exact:true}).first().click({timeout:10000})
    await visible(frame.locator('#detail .Current'))
    await visible(apply)
    assert(await apply.isDisabled())
    assert.equal(await frame.locator('#status').innerText(),'Карточка актуальна')
    assert.equal(calls.filter(x=>x==='search').length,searches)
    assert(!await input.isVisible())
    console.log('duplicate guarded and bound card compared without search')
  }
  await p.goto(url+'k2cmdb/?admin')
  await visible(p.getByText('Вход в K2',{exact:true}))
  const adminStatus=path=>p.evaluate(async path=>(await fetch('api/v1/'+path)).status,path)
  assert.equal(await adminStatus('mapping/profiles'),401)
  const qa=process.env.K2_TEST_STATE
  const signIn=async (login,password)=>{
    await p.locator('input[name=login]').fill(login)
    await p.locator('input[type=password]').fill(password)
    await p.getByText('Войти',{exact:true}).click()
  }
  let password=process.env.K2_ADMIN_PASSWORD
  if(qa&&!process.env.K2_ADMIN_PASSWORD){
    assert(/^dist\/auth-smoke-\d+$/.test(qa))
    const initial=await readFile(qa+'/bootstrap-admin-password.txt','utf8')
    await signIn('admin',initial)
    await visible(p.getByText('Смена временного пароля'))
    assert.equal(await adminStatus('auth/settings'),403)
    password=randomBytes(24).toString('hex')
    for(const [i,v] of [initial,password,password].entries())await p.locator('input[type=password]').nth(i).fill(v)
    await p.getByText('Сменить пароль',{exact:true}).click()
    await visible(p.getByText('Вход в K2',{exact:true}))
  }
  if(password){
  await signIn(process.env.K2_ADMIN_LOGIN||'admin',password)
  await visible(p.getByText('Маппинг атрибутов'))
  assert.equal(await p.locator('.rule:visible').count(),1)
  assert.equal(await p.locator('.rule:visible .options:visible').count(),0)
  assert((await p.locator('#menu').boundingBox()).x>1000)
  await visible(p.getByText('HrExternalId',{exact:true}).first())
  await p.getByText('Проверить',{exact:true}).click({timeout:7000})
  await p.waitForTimeout(1200)
  assert.equal(await p.locator('#status').innerText(),'Профиль прошёл проверку')
  if(process.env.K2_PROFILE_TEST==='1'){
    const report=await p.evaluate(async()=>{
      async function api(path,body,method=body?'POST':'GET'){
        const r=await fetch('api/v1/'+path,{method,headers:{'Content-Type':'application/json','X-K2':'1'},body:JSON.stringify(body)})
        const data=await r.json()
        if(!r.ok)throw Error(data.title+' '+r.status)
        return data
      }
      const state=await api('mapping/profiles')
      const original=state.profiles.LegalEntity
      if(original.className!=='K2TestLegalEntity')throw Error('Not a test class')
      const preview=await api('mapping/preview',{type:'LegalEntity',id:'1',profile:original})
      const saved=await api('mapping/profiles/LegalEntity',original,'PUT')
      const next=await api('mapping/profiles')
      const imported=await api('import/preview',{type:'LegalEntity',id:'1',className:original.className,card:{}})
      return {version:saved.version,previous:original.version,loaded:next.profiles.LegalEntity.version,
        history:next.versions.some(x=>x.version===original.version&&x.type==='LegalEntity'),same:preview.Description===imported.fields.Description}
    })
    console.log(report)
    assert(report.same&&report.loaded===report.previous+1&&report.history)
  }
  await p.screenshot({path:'dist/mapping.png'})
  await p.getByText('Добавить поле',{exact:true}).click()
  assert.equal(await p.locator('.rule:visible').count(),2)
  await p.locator('.rule:visible').last().getByTitle('Параметры поля').click()
  await visible(p.locator('.rule .options:visible'))
  await p.setViewportSize({width:375,height:780})
  assert(await p.locator('body').evaluate(body=>[body,...body.querySelectorAll('section,.rule')].every(n=>n.scrollWidth<=n.clientWidth+1)))
  await p.screenshot({path:'dist/admin-narrow.png',fullPage:true})
  await p.setViewportSize({width:1440,height:940})
  p.once('dialog',dialog=>dialog.accept())
  await p.getByText('Настройки',{exact:true}).click()
  await visible(p.getByText('Настройки сверки',{exact:true}))
  assert.equal(await p.locator('#detail input:visible').count(),3)
  await p.locator('#detail select').selectOption('InvalidationClassFilter')
  assert.equal(await p.locator('#detail input:visible').count(),4)
  const saveSettings=p.getByText('Сохранить настройки',{exact:true})
  assert(await saveSettings.isDisabled())
  const days=p.locator('#detail input[type=number]')
  const original=await days.inputValue()
  await days.fill(original==='59'?'60':'59')
  assert(await saveSettings.isEnabled())
  await days.fill(original)
  assert(await saveSettings.isDisabled())
  await p.screenshot({path:'dist/settings.png'})
  await p.locator('#menu').getByText('Развёртывание схемы').click()
  await visible(p.getByText('Проверить схему',{exact:true}))
  assert.equal(await p.locator('.entity').count(),8)
  await p.screenshot({path:'dist/schema.png'})
  await p.setViewportSize({width:375,height:780})
  assert(await p.locator('#detail').evaluate(n=>n.scrollWidth<=n.clientWidth+1))
  await p.setViewportSize({width:1440,height:940})
  await p.getByText('Проверить схему',{exact:true}).click()
  await p.getByText('Изменения не требуются',{exact:true}).waitFor({timeout:30000})
  await p.locator('#menu').getByText('Журнал операций').click()
  await visible(p.getByText('Журнал развёртываний',{exact:true}))
  if(process.env.K2_CUSTOM_PAGE==='1'){
    const embedded=await p.context().newPage()
    await embedded.goto(url+'ui/#custompages/K2Mapping')
    const console=embedded.frameLocator('iframe[src="/cmdbuild/k2cmdb/?admin"]')
    await console.getByText('Развёртывание схемы',{exact:true}).click({timeout:15000})
    try{
      await console.getByText('Проверить схему',{exact:true}).waitFor({timeout:20000})
      await visible(console.getByText('Проверить схему',{exact:true}))
    }finally{await embedded.screenshot({path:'dist/custompage.png'})}
    await embedded.close()
  }
  await p.locator('#menu').getByText('Авторизация').click()
  await visible(p.getByText('Проверить вход',{exact:true}))
  for(const provider of ['LDAP','SAML2','OIDC','Local']){
    await p.locator('#detail select').first().selectOption(provider)
    assert.equal(await p.locator('textarea:visible').count(),provider==='Local'?0:1)
    assert(await p.getByText('Применить',{exact:true}).isDisabled())
    if(provider==='OIDC')await p.screenshot({path:'dist/auth.png'})
  }
  if(qa){
    await p.locator('input[name=login]:visible').fill('admin')
    await p.locator('input[type=password]:visible').fill(password)
    await p.getByText('Проверить вход',{exact:true}).click()
    await visible(p.getByText(/Доступ администратора подтверждён/))
    assert(await p.getByText('Применить',{exact:true}).isEnabled())
    await p.locator('#detail select').first().selectOption('LDAP')
    assert(await p.getByText('Применить',{exact:true}).isDisabled())
    await p.locator('#detail select').first().selectOption('Local')
    await p.locator('input[name=login]:visible').fill('admin')
    await p.locator('input[type=password]:visible').fill(password)
    await p.getByText('Проверить вход',{exact:true}).click()
    await visible(p.getByText(/Доступ администратора подтверждён/))
    p.once('dialog',dialog=>dialog.accept())
    await p.getByText('Применить',{exact:true}).click()
    await visible(p.getByText('Вход в K2',{exact:true}))
    await signIn('admin',password)
    await visible(p.getByText('Маппинг атрибутов'))
  }
  console.log('mapping validated, settings, right menu and access loaded')
  }else console.log('admin login required; authenticated checks skipped')
  const results=await p.evaluate(async()=>{
    const call=async(path,body,headers=true)=>{
      const res=await fetch('api/v1/'+path,{method:body?'POST':'GET',headers:{'Content-Type':'application/json',...(headers?{'X-K2':'1'}:{})},body:JSON.stringify(body)})
      if(!headers)return res.status
      const data=await res.json()
      if(!res.ok)throw Error(data.title)
      return data
    }
    const results=[]
    const excluded=await call('import/preview',{type:'Person',id:'F12',className:'K2TestPerson',card:{HrRobotExcluded:true}})
    if(!excluded.blocked||Object.keys(excluded.fields).length)throw Error('Manual exclusion lost')
    const queries={LegalEntity:'Тест',ManagerialUnit:'Управление',AdministrativeUnit:'Отдел',RegularPosition:'Специалист',
      Position:'Специалист',Person:'Тестов',Employee:'Тестов',Employment:'Тестов'}
    for(const [type,className] of Object.entries((await call('catalog/types')).classes)){
      const empty=await call('catalog/search',{type,term:'   '})
      if(empty.total||empty.items.length)throw Error('Empty search returned results')
      const {items,total}=await call('catalog/search',{type,term:queries[type]})
      const {id}=items.find(i=>i.importStatus==='New')
      const preview=await call('import/preview',{type,className,id,card:{}})
      results.push([type,total,preview.fields.HrExternalId===id,!!preview.fields.EmployeeID])
    }
    return {results,denied:await call('catalog/search',{type:'Employee'},false)}
  })
  console.log(results)
  assert.equal(results.denied,403)
  assert.equal(results.results.length,8)
  assert(results.results.every(r=>r[2]))
  assert(results.results.some(r=>r[0]==='Employee'&&r[3]))
  if(password&&process.env.K2_NO_WORKER==='1'){
    const code=await p.evaluate(async()=> (await fetch('api/v1/sync/run',{method:'POST',
      headers:{'Content-Type':'application/json','X-K2':'1'},body:'{}'})).status)
    assert.equal(code,503)
    console.log('missing worker blocked')
  }
  if(password){
    if(qa){
      await p.locator('#menu').getByText('Авторизация').click()
      await p.getByText(/Локальные пользователи/).click()
      const form=p.locator('#detail details form')
      const temporary=randomBytes(24).toString('hex')
      await form.locator('input[name=login]').fill('reader')
      await form.locator('input[type=password]').fill(temporary)
      p.once('dialog',dialog=>dialog.accept())
      await form.locator('button').click()
      await visible(p.getByText('Вход в K2',{exact:true}))
      await signIn('reader',temporary)
      await visible(p.getByText('Смена временного пароля'))
      const next=randomBytes(24).toString('hex')
      for(const [i,v] of [temporary,next,next].entries())await p.locator('input[type=password]').nth(i).fill(v)
      await p.getByText('Сменить пароль',{exact:true}).click()
      await visible(p.getByText('Вход в K2',{exact:true}))
      await signIn('reader',next)
      await visible(p.getByText('Маппинг атрибутов'))
      assert.equal(await p.getByText('Опубликовать',{exact:true}).count(),0)
      assert.equal(await adminStatus('sync/status'),403)
      assert.equal(await adminStatus('auth/settings'),403)
      assert.equal(await adminStatus('schema/config'),403)
      console.log('viewer can read profiles only')
    }
    await p.locator('#menu').getByText('Выйти').click()
    await visible(p.getByText('Вход в K2',{exact:true}))
    assert.equal(await adminStatus('sync/status'),401)
  }
  if(process.env.K2_WRITE_TEST==='1'){
    await p.goto(url+'ui/#classes/K2TestEmployee/cards')
    await p.getByText('Add card Тест Кадры: Сотрудник',{exact:true}).first().click({timeout:12000})
    await p.getByText('Кадровая выгрузка',{exact:true}).first().click({timeout:6000})
    await frame.locator('#term').fill('E200')
    await frame.getByText('Найти',{exact:true}).click()
    await frame.locator('#results button[data-id="E200"]').click({timeout:5000})
    await apply.click({timeout:5000})
    await p.getByText('Save and close',{exact:true}).last().click({timeout:4000})
    await p.waitForTimeout(1700)
    const result=await p.evaluate(async()=>{
      const es=await (await fetch('/cmdbuild/services/rest/v3/classes/K2TestEmployee/cards')).json()
      const cardId=es.data.find(e=>e.HrExternalId==='E200')?._id
      if(!cardId)return {error:'missing saved employee'}
      const dep=async(path,selected)=>await (await fetch('/cmdbuild/k2cmdb/api/v1/import/dependencies/'+path,{method:'POST',
        headers:{'Content-Type':'application/json','X-K2':'1'},body:JSON.stringify({type:'Employee',id:'E200',cardId,selected})})).json()
      const before=await dep('preview')
      const applied=await dep('apply',['Person:F200'])
      const after=await dep('preview')
      return {cardId,before,applied,after}
    })
    console.log(result)
    assert.equal(result.after.find(r=>r.type==='Person').state,'Связано')
  }
}catch(err){
  await p.screenshot({path:'dist/smoke-failure.png'})
  throw err
}finally{await browser.close()}
