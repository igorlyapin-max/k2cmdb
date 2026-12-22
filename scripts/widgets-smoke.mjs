// Local test stand only. QA cards and SQLite jobs are retained for inspection.
import assert from 'node:assert/strict'
import {createRequire} from 'node:module'
const {chromium}=createRequire(import.meta.url)('playwright')
const browser=await chromium.launch({headless:true,executablePath:process.env.CHROME})
const page=await browser.newPage({viewport:{width:1440,height:940}})
page.setDefaultTimeout(18000)
page.setDefaultNavigationTimeout(60000)
const base='http://127.0.0.1:5102/cmdbuild/'
const cls='K2TestPerson',biz='K2TestBusinessObject'
const prefix='K2-QA-'+Date.now()
const ui=base+'ui/#classes/'+cls+'/cards'
const errors=[]
page.on('pageerror',error=>{errors.push(error.message);console.log('pageerror',error.message.slice(0,200))})
page.on('response',async r=>{
  if(!r.ok()&&r.url().includes('/k2cmdb/api/'))console.log(r.status(),r.url(),(await r.json().catch(()=>({}))).title)
})
page.on('dialog',d=>d.accept())
async function rest(path,body,method='POST'){
  const r=await page.request.fetch(base+'services/rest/v3/'+path,{method:body?method:'GET',data:body})
  assert(r.ok(),path+' '+r.status())
  const data=await r.json()
  assert(data.success!==false,path)
  return data.data
}
const cards=name=>'classes/'+name+'/cards'
const person=id=>rest(cards(cls)+'/'+id)
const resource=id=>rest(cards(biz)+'/'+id)
const add=(name,body)=>rest(cards(name),body)
const domain='K2Responsible'
const link=(id,to)=>rest('domains/'+domain+'/relations',{_type:domain,_sourceType:biz,_sourceId:id,_destinationType:cls,_destinationId:to})
const related=async id=>(await rest(cards(biz)+'/'+id+'/relations')).filter(r=>r._type===domain).map(r=>r._destinationId)
async function api(path,data,status=200){
  const res=await page.request.fetch(base+'k2cmdb/api/v1/'+path,{method:data?'POST':'GET',data,
    headers:{Origin:new URL(base).origin,'X-K2':'1'}})
  assert.equal(res.status(),status,path)
  return res.json()
}
async function narrow(frame){
  const el=page.locator(frame)
  const old=await el.getAttribute('style')
  await el.evaluate(e=>e.style.setProperty('width','375px','important'))
  const body=el.contentFrame().locator('body')
  assert(await body.evaluate(b=>[b,...b.querySelectorAll('section,table,button')].every(n=>n.scrollWidth<=n.clientWidth+1)))
  await el.evaluate((e,v)=>e.setAttribute('style',v),old)
}
async function dashboard(){
  // Wait for Ext to finish its initial route before switching to the card hash.
  await page.goto('about:blank')
  await page.goto(base+'ui/')
  await page.getByText('Item situation',{exact:true}).first().waitFor({timeout:60000})
}
async function showCard(id,title){
  await page.goto(ui+(id?'/'+id+'/edit':''))
  if(!id)await page.getByText('Add card Тест Кадры: Физическое лицо',{exact:true}).first().click()
  await page.getByText(title,{exact:true}).first().click()
}
async function auditSmoke(other,to,hr){
  if(!process.env.K2_ADMIN_PASSWORD){
    console.log('SKIP: audit requires K2_ADMIN_PASSWORD')
    return
  }
  await api('auth/login',{login:process.env.K2_ADMIN_LOGIN||'admin',password:process.env.K2_ADMIN_PASSWORD})
  await page.goto(base+'k2cmdb/?admin')
  const nav=name=>page.locator('#menu').getByRole('button',{name,exact:true})
  await nav('Настройки').click()
  const days=page.locator('#detail input[type=number]')
  const original=await days.inputValue()
  await days.fill(original==='37'?'38':'37')
  const started=Promise.withResolvers(),release=Promise.withResolvers()
  await page.route('**/sync/settings',async route=>{
    started.resolve()
    await release.promise
    await route.fulfill({json:{}})
  },{times:1})
  await page.getByText('Сохранить настройки',{exact:true}).click()
  await started.promise
  const refreshed=page.waitForResponse(r=>r.url().endsWith('/sync/status'))
  try{assert(await days.evaluate(n=>!!n.closest('[inert]')))}
  finally{release.resolve()}
  await refreshed
  await page.waitForFunction(v=>document.querySelector('#detail input[type=number]')?.value===v,original)
  const root='audit/data/'
  const find=(kind,state='open')=>api('audit/findings?type=Person&limit=1&q='+other._id+'&kind='+kind+'&state='+state)
  async function scan(id){
    const until=Date.now()+90000
    while(Date.now()<until){
      const {latest,published}=await api(root+'status')
      assert.equal(latest.id,id)
      if(latest.state==='Completed'){
        assert.equal(published.types,8)
        assert(published.scanned>=3)
        return
      }
      assert(['Ready','Running'].includes(latest.state),JSON.stringify(latest))
      await page.waitForTimeout(500)
    }
    throw Error('Audit timeout')
  }
  await nav('Аудит данных').click()
  const run=page.getByRole('button',{name:'Запустить аудит'})
  const accepted=page.waitForResponse(r=>r.url().endsWith('/audit/data'))
  await run.click()
  const response=await accepted
  assert.equal(response.status(),202)
  const {id}=await response.json()
  await scan(id)
  const pair=await find('Pair')
  assert(pair.total>=1)
  assert.equal(pair.items.length,1)
  const row=pair.items[0]
  assert.deepEqual([row.card,row.other].sort(),[String(other._id),String(to._id)].sort())
  assert(row.excluded||row.otherExcluded)
  const candidate=await find('HR')
  assert.equal(candidate.items[0].hr,hr)
  const page1=await api(root+'findings?limit=1')
  const page2=await api(root+'findings?limit=1&offset=1&runId='+page1.runId)
  assert.notEqual(page1.items[0].id,page2.items[0].id)
  await page.getByText('Обновить',{exact:true}).click()
  await page.getByLabel('Поиск',{exact:true}).fill(String(other._id))
  await page.getByLabel('Совпадение',{exact:true}).selectOption('Pair')
  const pairAction=page.locator('.audit-grid').getByRole('button',{name:'Объединить',exact:true}).first()
  await pairAction.waitFor()
  const bounds=await pairAction.boundingBox()
  assert(bounds&&bounds.width>10&&bounds.height>10)
  const reject=root+'findings/'+row.id+'/reject'
  await api(reject,{fingerprint:'stale'},409)
  await api('audit/dismiss',{id:row.id,fingerprint:row.fingerprint,reason:'QA'})
  await scan((await api(root+'run',{},202)).id)
  assert.equal((await find('Pair','rejected')).items[0].fingerprint,row.fingerprint)
  await rest(cards(cls)+'/'+other._id,{Code:prefix+'-changed'},'PUT')
  await scan((await api(root+'run',{},202)).id)
  assert.notEqual((await find('Pair')).items[0].fingerprint,row.fingerprint)
  assert(!(await person(other._id)).HrExternalId)
  await api('auth/logout',{})
}
try{
  await page.goto(base+'ui/')
  await page.locator('input[type=password]:visible').waitFor()
  await page.locator('input:visible').first().fill(process.env.CMDBUILD_USERNAME)
  await page.locator('input[type=password]:visible').fill(process.env.CMDBUILD_PASSWORD)
  await page.keyboard.press('Enter')
  await page.waitForTimeout(4400)
  const people=await rest(cards(cls)+'?limit=10000')
  const n=Array.from({length:40},(_,i)=>150-i).find(i=>!people.some(c=>c.HrExternalId==='F'+i||c.Description?.startsWith('Тестов0'+i+' ')))
  assert(n)
  const hr='F'+n
  const name='Тестов0'+n+(n%2?' Иван Петрович':' Анна Петровна')
  const old=await add(cls,{Code:prefix+'-old',Description:prefix+' источник',HrRobotExcluded:true,IsInactive:true})
  const to=await add(cls,{Code:prefix+'-target',Description:name,HrRobotExcluded:true})
  const other=await add(cls,{Code:prefix+'-other',Description:name})
  const a=await add(biz,{Description:prefix+' general'})
  const b=await add(biz,{Description:prefix+' reference',Owner:old._id})
  const c=await add(biz,{Description:prefix+' excluded',HrRobotExcluded:true})
  await link(a._id,old._id);await link(c._id,old._id)
  console.log('QA',old._id,to._id,hr)
  const from=String(old._id)
  const list=await api('resources/list',{from})
  const selected=[list.rows.find(x=>x.cardId===String(a._id)).id]
  const choose={from,to:String(to._id),selected}
  const preview=await api('resources/preview',choose)
  assert.equal(preview.rows.length,1)
  await rest(cards(biz)+'/'+a._id,{Description:prefix+' edited'},'PUT')
  const stale=await api('resources/apply',{token:preview.token},409)
  assert.match(stale.title,/ресурса изменилось/)
  const jobsPath='jobs?from='+encodeURIComponent(from)
  assert.deepEqual(await api(jobsPath),[])
  assert.deepEqual(await related(a._id),[old._id])
  await api('resources/apply',{token:preview.token},409)
  await api('resources/preview',{...choose,from:choose.to,to:choose.to},422)
  await link(a._id,other._id)
  assert.equal((await api('resources/preview',{...choose,to:String(other._id)})).token,null)
  const t=page.frameLocator('iframe[src="/cmdbuild/k2cmdb/?resources"]')
  await showCard(old._id,'Перепривязать ресурсы')
  await t.getByText('Назначения: 3',{exact:true}).waitFor()
  await t.getByLabel('Получатель').fill(to.Code)
  await t.getByRole('button',{name:new RegExp(to.Code)}).click()
  await t.getByTitle('Выбрать все доступные').check()
  assert.equal(await t.locator('td input:checked').count(),2)
  assert.equal(await t.locator('td input:disabled').count(),1)
  await page.screenshot({path:'dist/resources.png'})
  await narrow('iframe[src="/cmdbuild/k2cmdb/?resources"]')
  const check=t.getByRole('button',{name:'Проверить перенос',exact:true})
  const delayed=Promise.withResolvers(),release=Promise.withResolvers()
  await page.route('**/resources/preview',async route=>{
    delayed.resolve()
    await release.promise
    await route.continue()
  },{times:1})
  await check.click()
  await delayed.promise
  const response=page.waitForResponse(r=>r.url().endsWith('/resources/preview'))
  await t.getByRole('button',{name:'Изменить'}).click()
  release.resolve()
  await (await response).finished()
  await page.waitForTimeout(250)
  assert(await check.isDisabled())
  await t.getByRole('button',{name:new RegExp(to.Code)}).click()
  console.log('OK: stale preview ignored')
  await t.getByText('Проверить перенос',{exact:true}).click()
  const accepted=page.waitForResponse(r=>r.url().endsWith('/resources/apply'))
  await t.getByText('Перепривязать (2)',{exact:true}).click()
  const responseJob=await accepted
  assert.equal(responseJob.status(),202)
  const {id}=await responseJob.json()
  assert(id)
  const submitted=responseJob.request().postDataJSON()
  await t.locator('.job-view[data-state]').waitFor()
  assert.equal(await t.locator('.job-view').getAttribute('data-job-id'),id)
  assert.equal(await t.getByRole('button',{name:/^(Пауза|Продолжить|Повторить)$/}).count(),0)
  // A fast worker can finish while the widget is closed.
  await dashboard()
  const reopening=page.waitForResponse(r=>r.url().endsWith('/'+jobsPath))
  await showCard(old._id,'Перепривязать ресурсы')
  const reopened=await (await reopening).json()
  assert.equal(reopened.length,1)
  assert.equal(reopened[0].id,id)
  if(reopened[0].state==='Completed'){
    await t.getByRole('button',{name:'Мои задания',exact:true}).click()
    await t.locator('.records-grid tr').filter({hasText:id}).getByRole('button',{name:'Открыть'}).click()
  }
  await t.getByText('Результат переноса',{exact:true}).waitFor({timeout:60000})
  const completed=t.locator('.job-view[data-state="Completed"]')
  assert.equal(await completed.getAttribute('data-job-id'),id)
  assert.equal(await completed.locator('.job-items tr').count(),3)
  assert.equal(await completed.getByRole('button',{name:/^(Пауза|Продолжить|Повторить)$/}).count(),0)
  await narrow('iframe[src="/cmdbuild/k2cmdb/?resources"]')
  console.log(await t.locator('#status').innerText())
  assert.deepEqual((await related(a._id)).sort(),[to._id,other._id].sort())
  assert.deepEqual(await related(c._id),[old._id])
  assert.equal((await resource(b._id)).Owner,to._id)
  const job=await api('jobs/'+id)
  const items=await api('jobs/'+id+'/items')
  assert.equal(job.id,id)
  assert.equal(job.kind,'Manual')
  assert.equal(job.state,'Completed')
  assert.equal(String(job.from),from)
  assert.equal(String(job.to),choose.to)
  assert(job.actor)
  assert.equal(job.total,2)
  assert.equal(job.completed,2)
  assert.equal(job.conflicts,0)
  assert.deepEqual(items.map(i=>i.domain).sort(),[domain,'K2TestOwner'].sort())
  assert.equal(new Set(items.map(i=>i.id)).size,2)
  assert(items.every(i=>i.state==='Completed'&&i.attempts>0&&!i.error))
  assert.equal((await api('resources/apply',submitted,202)).id,id)
  assert.deepEqual((await api(jobsPath)).map(j=>j.id),[id])
  const f=page.frameLocator('iframe[src="/cmdbuild/k2cmdb/"]')
  await dashboard()
  await showCard(other._id,'Кадровая выгрузка')
  await f.locator('#term').fill(hr)
  await f.locator('[data-id="'+hr+'"]').click()
  await f.getByText('Это другой человек',{exact:true}).click()
  await f.getByText('Текущая карточка отклонена. Выберите другую запись HR.',{exact:true}).waitFor()
  assert.equal(await f.locator('#detail .primary').count(),0)
  assert(!(await person(other._id)).HrExternalId)
  await f.locator('[data-id="'+hr+'"]').click()
  await f.getByRole('button',{name:new RegExp(other.Code)}).click()
  await page.evaluate(()=>{
    const record=Ext.ComponentQuery.query('classes-cards-card-edit').find(c=>c.isVisible(true)).lookupViewModel().get('theObject')
    record.set('LastName','Ручное значение')
  })
  await f.getByText('Обогатить существующую',{exact:true}).click()
  await page.getByText(/Карточка содержит несохранённые изменения/).first().waitFor()
  assert(await page.evaluate(()=>Ext.ComponentQuery.query('classes-cards-card-edit').some(c=>{
    const r=c.lookupViewModel()?.get('theObject')
    return r?.get('LastName')==='Ручное значение'&&!r.get('HrExternalId')
  })))
  console.log('OK: unsaved input retained')
  await dashboard()
  await auditSmoke(other,to,hr)
  for(const save of [false,true]){
    await dashboard()
    await showCard(null,'Кадровая выгрузка')
    await f.locator('#term').fill(hr)
    await f.locator('[data-id="'+hr+'"]').click()
    await f.getByText('Это другой человек',{exact:true}).waitFor()
    assert.equal(await f.locator('.candidates button').count(),2)
    if(!save){
      await f.getByText('Это другой человек',{exact:true}).click()
      await f.locator('#detail .primary').waitFor()
      await f.locator('[data-id="'+hr+'"]').click()
    }
    await f.getByRole('button',{name:new RegExp(to.Code)}).click()
    const apply=f.getByText('Обогатить существующую',{exact:true})
    await apply.waitFor()
    await page.screenshot({path:'dist/enrichment.png'})
    await narrow('iframe[src="/cmdbuild/k2cmdb/"]')
    await apply.click()
    await page.waitForFunction(({hr,id})=>Ext.ComponentQuery.query('classes-cards-card-edit').some(c=>{
      const r=c.lookupViewModel()?.get('theObject')
      return r&&String(r.getId())===String(id)&&r.get('HrExternalId')===hr&&!r.get('HrRobotExcluded')
    }),{hr,id:to._id})
    assert(!(await person(to._id)).HrExternalId)
    await page.getByText(save?'Save and close':'Cancel',{exact:true}).last().click()
    await page.waitForTimeout(1600)
    const saved=await person(to._id)
    assert.equal(!!saved.HrRobotExcluded,!save)
    assert.equal(saved.HrExternalId||'',save?hr:'')
    assert.equal(saved.Code,to.Code)
    assert.equal((await rest(cards(cls)+'?limit=10000')).length,people.length+3)
    assert.equal((await resource(b._id)).Owner,to._id)
    assert.deepEqual((await related(a._id)).sort(),[to._id,other._id].sort())
    console.log('Enrichment',save?'saved':'cancelled')
  }
  assert.deepEqual(errors,[])
} catch(e){
  await page.screenshot({path:'dist/widgets-error.png'})
  throw e
} finally {await browser.close()}
