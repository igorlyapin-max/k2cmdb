// Local test stand only. QA cards and transfer history are retained for inspection.
import assert from 'node:assert/strict'
import {createRequire} from 'node:module'
const {chromium}=createRequire(import.meta.url)('playwright')
const browser=await chromium.launch({headless:true,executablePath:process.env.CHROME})
const page=await browser.newPage({viewport:{width:1440,height:940}})
page.setDefaultTimeout(18000)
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
  const res=await page.request.post(base+'k2cmdb/api/v1/'+path,{data,headers:{Origin:new URL(base).origin,'X-K2':'1'}})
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
async function showCard(id,title){
  await page.goto(ui+(id?'/'+id+'/edit':''))
  if(!id)await page.getByText('Add card Тест Кадры: Физическое лицо',{exact:true}).first().click()
  await page.getByText(title,{exact:true}).first().click()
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
  const stale=await api('resources/apply',{token:preview.token})
  assert.equal(stale.results[0].status,'Конфликт')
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
  await t.getByText('Перепривязать (2)',{exact:true}).click()
  await t.getByText('Результат переноса',{exact:true}).waitFor()
  console.log(await t.locator('#status').innerText())
  assert.deepEqual((await related(a._id)).sort(),[to._id,other._id].sort())
  assert.deepEqual(await related(c._id),[old._id])
  assert.equal((await resource(b._id)).Owner,to._id)
  const logs=(await rest(cards('HrRelationTransferLog')+'?limit=10000')).filter(l=>l.OldTargetCardId===String(old._id))
  assert.equal(logs.length,2)
  assert(logs.every(l=>l.Result==='Done'&&l.Initiator&&l.BatchId===logs[0].BatchId))
  const f=page.frameLocator('iframe[src="/cmdbuild/k2cmdb/"]')
  await page.goto(base+'ui/')
  await page.reload()
  await page.waitForTimeout(2500)
  await showCard(other._id,'Кадровая выгрузка')
  await f.locator('#term').fill(hr)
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
  for(const save of [false,true]){
    await page.goto(base+'ui/')
    await page.reload()
    await page.waitForTimeout(2500)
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
