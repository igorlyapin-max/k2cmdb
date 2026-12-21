// Isolated REST fixture: no requests to a real CMDBuild or HR installation.
import assert from 'node:assert/strict'
import {spawn} from 'node:child_process'
import {once} from 'node:events'
import {createRequire} from 'node:module'
import {randomBytes} from 'node:crypto'
import {mkdtemp,readFile} from 'node:fs/promises'
import {createServer,request} from 'node:http'
import {resolve} from 'node:path'
import {tmpdir} from 'node:os'
import {setTimeout as delay} from 'node:timers/promises'
const {chromium}=createRequire(import.meta.url)('playwright')
const classes={},attributes={},cards={},domains={},components={'custompages':[],'components/widget':[]}
const grants={admin_classes_modify:true,admin_domains_modify:true,admin_uicomponents_modify:true}
let failAt='',writes=0,serverError,limited=false
const relations=[]
function add(c){
  const name=c.name
  classes[name]={widgets:[],_can_read:true,_can_create:true,_can_update:true,...c}
  cards[name]=[]
  attributes[name]=[{name:'Description',active:true,writable:true,_can_read:true,_can_update:true,_can_create:true,type:'string'},
    {name:'IdClass',active:true,writable:false,mandatory:true,_can_read:true,type:'integer'}]
}
add({name:'Staff',description:'Сотрудники',type:'standard',active:true,widgets:[{_type:'Prior'}]})
cards.Staff.push({_id:1,Description:'Ручная карточка'})
attributes.Staff.push({name:'Archived',type:'boolean',active:true,writable:true,_can_update:true})
const fixture=createServer(async(req,res)=>{
  function send(data){res.setHeader('Content-Type','application/json');res.end(JSON.stringify({success:true,data}))}
  try{
    const path=new URL(req.url,'http://localhost').pathname.split('/rest/v3/')[1]
    if(path==='sessions/current')return send(limited?{role:'op',rolePrivileges:{}}:{role:'admins',rolePrivileges:grants})
    const [group,name,kind,id]=path.split('/')
    const schema=kind!=='cards'&&kind!=='relations'
    if(req.method!=='GET'||group==='classes'&&!name)assert.equal(req.headers['cmdbuild-view'],schema?'admin':undefined,path)
    const collection=components[path]|| (group==='classes'?(kind==='attributes'?attributes[name]:kind==='cards'?cards[name]:name?classes[name]:Object.values(classes)):
      name?domains[name]:Object.values(domains))
    assert(collection,'Unexpected request '+path)
    if(req.method==='GET'&&path.endsWith('/relations'))return send(relations.filter(l=>l._sourceType===name&&String(l._sourceId)===id))
    if(req.method==='GET'&&kind==='cards'&&id)return send(collection.find(c=>String(c._id)===id))
    const filter=new URL(req.url,'http://localhost').searchParams.get('filter')
    if(req.method==='GET'&&kind==='cards'&&filter){
      const keys=JSON.parse(filter).attribute.simple.value
      return send(collection.filter(c=>keys.includes(c.HrExternalId)))
    }
    if(req.method==='GET')return send(collection)
    writes++
    const buffers=[]
    for await(const chunk of req)buffers.push(chunk)
    const raw=Buffer.concat(buffers)
    if(components[path]){
      const n=path==='custompages'?'K2Mapping':raw.includes('K2ResourceTransfer.js')?'K2ResourceTransfer':'K2Import'
      assert(raw.includes(n+'.js')&&raw.includes(Buffer.from([80,75,3,4])))
      const entry={name:n,active:true,_id:components[path].length+5}
      components[path].push(entry)
      return send(entry)
    }
    const obj=JSON.parse(raw.toString())
    if(failAt&&(obj.name===failAt||path===failAt)){res.writeHead(503);return res.end()}
    if(kind==='relations'){relations.push({...obj,_is_direct:true});return send(obj)}
    if(group==='domains')return send(domains[obj.name]=obj)
    if(!name){add(obj);return send(obj)}
    if(kind==='attributes'){
      assert(!collection.some(a=>a.name===obj.name))
      collection.push({...obj,writable:true,_can_read:true,_can_create:true,_can_update:true})
      return send(obj)
    }
    if(kind==='cards'){
      const row=id?collection.find(c=>String(c._id)===id):{_id:collection.length+1}
      if(!id)collection.push(row)
      return send(Object.assign(row,obj,{_type:name,_beginDate:String(writes)}))
    }
    assert.equal(req.method,'PUT')
    send(classes[name]=obj)
  }catch(err){serverError=err;res.writeHead(500).end()}
})
fixture.listen(0,'127.0.0.1')
await once(fixture,'listening')
const prefix='/cmdbuild/k2cmdb/',backend='http://127.0.0.1:5163'
const proxy=createServer((req,res)=>{
  if(!req.url.startsWith(prefix))return res.writeHead(404).end()
  const upstream=request(backend+'/'+req.url.slice(prefix.length),{method:req.method,headers:req.headers},r=>{
    res.writeHead(r.statusCode,r.headers)
    r.pipe(res)
  })
  upstream.on('error',()=>res.writeHead(502).end())
  req.pipe(upstream)
})
proxy.listen(0,'127.0.0.1')
await once(proxy,'listening')
const origin='http://127.0.0.1:'+proxy.address().port
const dir=await mkdtemp(tmpdir()+'/k2-schema-')
const hr='http://127.0.0.1:5164'
const mock=spawn(process.env.DOTNET||'dotnet',['src/Mock/bin/Debug/net10.0/Mock.dll','--urls='+hr],{
  env:{HOME:process.env.HOME,PATH:process.env.PATH,ASPNETCORE_ENVIRONMENT:'Development'},stdio:'inherit'})
const service=spawn(process.env.DOTNET||'dotnet',['bin/Debug/net10.0/K2.dll'],{
  cwd:resolve('src/K2'),env:{HOME:process.env.HOME,PATH:process.env.PATH,ASPNETCORE_ENVIRONMENT:'Development',ASPNETCORE_URLS:backend,
    HR__Url:hr,HR__ExpectedCompanies:'1,2,3',HR__CacheMinutes:'0',AD__ManagerGids:'E1',Worker__TestDate:'2026-01-05',
    CMDB__WorkerUser:'fixture',CMDB__WorkerPassword:'fixture',Access__Operators:'op',Access__Companies__op:'1',
    Auth__StateDir:dir,PublicOrigin:origin,CMDB__Url:'http://127.0.0.1:'+fixture.address().port+'/cmdbuild'}})
let logs=''
service.stdout.on('data',d=>logs+=d)
service.stderr.on('data',d=>logs+=d)
let browser
try{
  for(let i=0;i<100;i++){
    if(service.exitCode!==null)throw Error('Test service stopped')
    if(await fetch(backend+'/health').then(r=>r.ok).catch(()=>false))break
    await delay(100)
  }
  browser=await chromium.launch({headless:true,executablePath:process.env.CHROME})
  const page=await browser.newPage()
  page.setDefaultTimeout(10000)
  const errors=[]
  page.on('pageerror',e=>errors.push(e.message))
  await page.context().addCookies([{name:'CMDBuild-Authorization',value:'fixture',url:origin}])
  await page.goto(origin+prefix+'?admin')
  const call=async(path,body,expected=200)=>{
    const [status,data]=await page.evaluate(async({path,body})=>{
      const r=await fetch('api/v1/'+path,{method:body?'POST':'GET',headers:{'X-K2':'1','Content-Type':'application/json'},body:JSON.stringify(body)})
      return [r.status,await r.json()]
    },{path,body})
    assert.equal(status,expected,path+' '+data.title)
    return data
  }
  const password=await readFile(dir+'/bootstrap-admin-password.txt','utf8'),next=randomBytes(24).toString('hex')
  await call('auth/login',{login:'admin',password})
  await call('auth/password',{password,newPassword:next})
  await call('auth/login',{login:'admin',password:next})
  await page.reload()
  const button=name=>page.getByRole('button',{name,exact:true})
  const select=name=>page.getByRole('combobox',{name,exact:true})
  await select('Физическое лицо').selectOption('create')
  await select('Сотрудник').selectOption('existing')
  const emp=page.locator('.entity').filter({hasText:'EmployeeGID'}).first()
  await emp.locator('input').first().fill('Staff')
  await emp.locator('summary').click()
  await emp.locator('details input').first().fill('Archived')
  await page.getByText('Домены связей',{exact:true}).click()
  await page.locator('details[open] select').selectOption('create')
  const preview=button('Проверить схему'),apply=button('Развернуть схему')
  await preview.click()
  await apply.waitFor()
  assert.equal(writes,0)
  page.on('dialog',d=>d.accept())
  await apply.click()
  await page.getByText('Схема развёрнута',{exact:true}).waitFor()
  assert.equal(cards.Staff[0].Description,'Ручная карточка')
  assert.deepEqual(classes.Staff.widgets.map(w=>w._type),['Prior','K2Import'])
  assert.deepEqual(classes.K2Person.widgets.map(w=>w._type),['K2Import','K2ResourceTransfer'])
  assert.equal(cards.HrSyncSettings[0].DryRun,true)
  assert.equal(domains.K2EmployeeToPerson.destination,'K2Person')
  const config=await call('schema/config')
  assert.equal(config.entities.Employee.flag,'Archived')
  const q={config,createClasses:[],createDomains:[]}
  const before=writes
  assert.equal((await call('schema/preview',q)).id,null)
  const key=attributes.Staff.find(a=>a.name==='HrExternalId')
  key.unique=false
  assert((await call('schema/preview',q)).blocked)
  key.unique=true
  grants.admin_classes_modify=false
  await call('schema/preview',q,403)
  grants.admin_classes_modify=true
  const profile=(await call('mapping/profiles')).profiles.Employee
  assert.equal(profile.rules.length,1)
  attributes.Staff.push({name:'Required',mandatory:true,active:true,type:'string',writable:true,_can_update:true})
  await call('mapping/validate',profile,422)
  await call('mapping/validate',{...profile,rules:[...profile.rules,{source:'FullName',target:'Required'}]})
  assert.equal(writes,before)
  config.entities.Position={className:'QAJob',label:'Единица',flag:'IsInactive',reason:'InactiveReason',links:{}}
  q.createClasses.push('QAJob')
  const start=async()=>{const {id}=await call('schema/preview',q);assert(id);return {id}}
  const stale=await start()
  cards.K2SchemaConfig[0]._beginDate='external'
  await call('schema/apply',stale,409)
  failAt='HrEntityType'
  const interrupted=await call('schema/apply',await start())
  assert.equal(interrupted.state,'failed')
  assert.equal((await call('schema/config')).entities.Position,undefined)
  failAt=''
  const ticket=await start()
  assert.equal((await call('schema/apply',ticket)).state,'done')
  await call('schema/apply',ticket,409)
  assert.equal((await call('schema/deployments')).length,3)
  assert.equal(domains.K2IdentityPerson.destination,'K2Person')
  assert.equal(attributes.K2PersonIdentity.find(a=>a.name==='PersonCard').domain,'K2IdentityPerson')
  attributes.Staff.pop()
  const fixturePerson={_id:3,_type:'K2Person',_beginDate:'1',HrExternalId:null,HrRobotExcluded:true,Description:'Тестов0001 Иван Петрович'}
  cards.K2Person.push(fixturePerson)
  const match={id:'F1',cardId:'3',className:'K2Person'}
  const prepare=()=>call('import/enrichment',match)
  const consume=(preview,expected=200,confirmRestore=true)=>call('import/enrichment/consume',{...match,confirmRestore,token:preview.token},expected)
  await consume(await prepare(),409,false)
  const staleMatch=await prepare()
  fixturePerson._beginDate='2'
  await consume(staleMatch,409)
  const current=await prepare()
  const fill=await consume(current)
  assert.equal(fill.fields.HrRobotExcluded,false)
  assert.equal(fill.fields.HrExternalId,'F1')
  assert.equal(fixturePerson.HrExternalId,null)
  await consume(current,409)
  cards.K2Person.pop()
  const bound=(n,key)=>({_id:n,_type:'K2Person',_beginDate:'1',Description:'Старая запись',HrExternalId:key,HrEntityType:'Person',HrMappingProfile:'Person',HrRobotExcluded:false,IsInactive:false,InactiveReason:null})
  cards.K2Person.push(bound(1,'F1'))
  const scenario=async Scenario=>{
    assert.equal(mock.exitCode,null)
    const res=await fetch(hr+'/test',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({Scenario,Day:4,Size:200})})
    assert.equal(res.status,200)
  }
  await scenario('missing-id')
  await button('Идентификация').click()
  await page.getByText(/Возможны ложные увольнения/).waitFor()
  await page.getByText('Источники по юрлицам').click()
  for(const i of [1,2])await select('ООО Тест '+i).selectOption('SAP')
  const loaded=page.waitForResponse(r=>r.url().endsWith('/identity')&&r.status()===200)
  await button('Сохранить источники').click()
  await loaded
  assert.equal(JSON.parse(cards.K2IdentityConfig[0].Payload)['1'],'SAP')
  assert.equal((await call('identity/migrate',{})).writes,1)
  assert.equal((await call('identity/migrate',{})).writes,0)
  assert.equal(cards.K2PersonIdentity[0].MatchStatus,'Incomplete')
  assert.equal((await call('sync/run',{})).warnings,1)
  assert.equal(cards.K2Observation.length,0)
  Object.assign(cards.HrSyncSettings[0],{Enabled:true,DryRun:false})
  await scenario('base')
  await call('sync/run',{})
  assert.equal(cards.K2PersonIdentity[0].PhysicalGID,'PH1')
  assert.equal(cards.K2Observation.length,1)
  const tab=await call('catalog/search',{type:'Employee',term:'0000002'})
  assert.equal(tab.items[0].id,'E2')
  await scenario('dismiss')
  await call('sync/run',{})
  assert.equal(cards.K2Person[0].IsInactive,true)
  assert.equal(cards.HrOffboardingCase[0].CaseStatus,'Waiting')
  await scenario('rehire')
  await call('sync/run',{})
  assert.equal(cards.K2Person.length,1)
  assert.equal(cards.K2Person[0].IsInactive,false)
  assert.equal(cards.HrOffboardingCase[0].CaseStatus,'Cancelled')
  assert.equal(cards.K2PersonIdentity.length,2)
  assert.equal((await call('catalog/search',{type:'Person',term:'F203'})).items[0].importStatus,'Imported')
  const previewReq={type:'Person',className:'K2Person',id:'F203'}
  assert((await call('import/preview',previewReq)).blocked)
  for(const id of ['F1','F203']){
    const view=await call('import/preview',{...previewReq,id,cardId:'1',card:cards.K2Person[0]})
    assert.equal(view.importStatus,'Current')
    assert.equal(view.sourceId,'F203')
    assert.deepEqual(view.alternatives,['F203'])
    assert.equal(view.fields.HrExternalId,undefined)
  }
  assert.equal((await call('identity/events',{employeeGID:'E1'}))[1].type,'Dismissed')
  cards.K2Person.push(bound(2,'F203'))
  assert.equal((await call('sync/run',{})).conflicts,2)
  await call('identity/confirm',{personGID:'F203',cardId:'1',duplicates:[]},409)
  await button('Идентификация').click()
  await page.locator('.identity-list tr').filter({hasText:'F203'}).getByRole('button',{name:'Открыть'}).click()
  await page.getByLabel('Основная карточка').fill('1')
  await button('Подтвердить привязку').click()
  await page.getByText('Конфликты: 0',{exact:false}).waitFor()
  assert.equal(cards.K2Person[1].HrRobotExcluded,true)
  assert.equal(cards.K2Person[1].HrExternalId,'F203')
  assert.equal(cards.K2PersonIdentity.find(i=>i.PersonGID==='F203').MatchMethod,'Manual')
  const proposal=async(personGID,primary)=>{
    const entries=(await call('identity')).entries
    const group=k=>entries.find(e=>e.key===k).group
    const source=group(personGID),target=group(primary)
    const cardId=target.cards.find(c=>c.key===primary).id
    const duplicates=[...new Set([...source.cards,...target.cards].map(c=>c.id))].filter(x=>x!==cardId)
    return {personGID,cardId,duplicates,expected:{source,target},cancelWaiting:true}
  }
  await call('identity/confirm',await proposal('F2','F1'))
  const choice=await call('import/preview',{...previewReq,id:'F2',cardId:'1',card:cards.K2Person[0]})
  assert.deepEqual(choice.alternatives,['F2','F203'])
  assert.equal(choice.fields.HrExternalId,undefined)
  await page.setViewportSize({width:390,height:800})
  assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth))
  for(const state of ['info-error','info-partial','info-conflict']){
    await scenario(state)
    const stats=await call('sync/run',{})
    assert.equal(state==='info-conflict'?stats.conflicts:stats.warnings,1,state)
  }
  assert.equal(cards.K2PersonIdentity.length,3)
  const resetPeople=()=>{
    for(const name of ['K2Person','K2Observation','K2IdentityMerge','K2PersonIdentity','HrOffboardingCase',
      'HrObjectInvalidationLog','K2Conflict'])cards[name].length=0
    cards.K2Person.push(bound(1,'F1'))
  }
  resetPeople()
  cards.K2Person.push(bound(2,'F32'))
  await scenario('base')
  await call('sync/run',{})
  const staleGroup=await proposal('F1','F32')
  const initialWrites=writes
  cards.K2Person[1].HrExternalId='F33'
  await call('identity/confirm',staleGroup,409)
  cards.K2Person[1].HrExternalId='F32'
  cards.K2Person[1]._beginDate='external'
  await call('identity/confirm',staleGroup,409)
  assert.equal(writes,initialWrites)
  const mergeBoth=await proposal('F1','F32')
  await call('identity/confirm',mergeBoth)
  const observation=k=>JSON.parse(cards.K2Observation.find(c=>c.RecordKey===k).Payload)
  assert.equal(observation('F1').absorbedBy,'F32')
  assert.deepEqual(observation('F32').jobs.map(j=>j.person).sort(),['F1','F32'])
  await call('identity/confirm',mergeBoth,409)
  await call('sync/run',{})
  assert.equal(cards.HrOffboardingCase.length,0)
  await scenario('dismiss')
  await call('sync/run',{})
  assert.equal(cards.K2Person[1].IsInactive,false)
  assert.deepEqual(observation('F32').jobs.map(j=>j.person),['F32'])
  assert.equal(cards.K2IdentityMerge.length,1)
  assert.equal(JSON.parse(cards.K2IdentityMerge[0].Payload).state,'Done')
  resetPeople()
  await scenario('base')
  await call('sync/run',{})
  await scenario('dismiss')
  await call('sync/run',{})
  const oldCase=cards.HrOffboardingCase[0]
  oldCase.WaitUntil='2026-01-06'
  cards.K2Person.push(bound(2,'F999'))
  const mergeWaiting=await proposal('F1','F999')
  const noWrites=writes
  await call('identity/confirm',{...mergeWaiting,cancelWaiting:false},409)
  cards.K2Person[0].InactiveReason+=' manual'
  await call('identity/confirm',mergeWaiting,409)
  assert.equal(writes,noWrites)
  cards.K2Person[0].InactiveReason=cards.HrObjectInvalidationLog[0].AppendedReason
  await call('identity/confirm',mergeWaiting)
  assert.equal(oldCase.CaseStatus,'Cancelled')
  assert.equal(cards.K2Person[0].IsInactive,false)
  assert.equal(cards.HrObjectInvalidationLog[0].Result,'Reversed')
  assert.equal(cards.HrOffboardingCase.length,1)
  await call('sync/run',{})
  assert.equal(cards.HrOffboardingCase[1].WaitUntil,'2026-03-06')
  assert.equal(cards.HrOffboardingCase[1].CaseStatus,'Waiting')
  assert.equal(cards.K2Person[1].IsInactive,true)
  const interruptedCase=cards.HrOffboardingCase[1]
  cards.HrRelationTransferLog.push({CaseId:interruptedCase.CaseId,Result:'Done'})
  await scenario('base')
  assert.equal((await call('sync/run',{})).conflicts,1)
  assert.equal(interruptedCase.CaseStatus,'Waiting')
  assert.equal(cards.K2Person[1].IsInactive,true)
  assert.equal(cards.HrObjectInvalidationLog.at(-1).Result,'Done')
  assert(cards.K2Conflict.some(c=>JSON.parse(c.Payload).code==='InterruptedOffboarding'))
  cards.HrRelationTransferLog.pop()
  resetPeople()
  await scenario('base')
  await call('sync/run',{})
  await scenario('dismiss')
  await call('sync/run',{})
  cards.K2Person.push(bound(2,'F32'))
  await call('identity/confirm',await proposal('F1','F32'))
  await call('sync/run',{})
  assert.deepEqual(cards.HrOffboardingCase.map(c=>c.CaseStatus),['Cancelled'])
  assert.equal(cards.K2Person[1].IsInactive,false)
  resetPeople()
  await scenario('base')
  await call('sync/run',{})
  cards.K2Person.push(bound(2,'F32'))
  const interruptedMerge=await proposal('F32','F1')
  failAt='classes/K2PersonIdentity/cards/1'
  await call('identity/confirm',interruptedMerge,503)
  failAt=''
  await scenario('dismiss')
  assert.equal((await call('sync/run',{})).conflicts,1)
  assert.equal(cards.HrOffboardingCase.length,0)
  await call('identity/confirm',interruptedMerge,409)
  assert.equal(cards.K2IdentityMerge.length,1)
  assert.equal(JSON.parse(cards.K2IdentityMerge[0].Payload).state,'Pending')
  console.log('OK: stale group, observation union, waiting restart, active alias, interrupted merge barrier')
  for(const type of ['LegalEntity','ManagerialUnit']){
    const className='QA'+type
    config.entities[type]={className,label:type,flag:'IsInactive',reason:'InactiveReason',links:{}}
    q.createClasses.push(className)
    const domain='QAPositionTo'+type
    config.entities.Position.links[type]=domain
    q.createDomains.push(domain)
  }
  assert.equal((await call('schema/apply',await start())).state,'done')
  cards.QAJob.push({_id:10,HrExternalId:'P1',HrMappingProfile:'Position',HrEntityType:'Position'})
  cards.QALegalEntity.push({_id:11,HrExternalId:'1',HrMappingProfile:'',HrEntityType:'LegalEntity'})
  const dep={type:'Position',cardId:'10',id:'P1'}
  const previewDeps=()=>call('import/dependencies/preview',dep)
  const applyDeps=(selected,status)=>call('import/dependencies/apply',{...dep,selected},status)
  const legal='LegalEntity:1',unit='ManagerialUnit:M1'
  const preflight=writes
  assert.equal((await previewDeps()).find(r=>r.type==='LegalEntity').state,'Конфликт')
  await applyDeps([legal],409)
  cards.QALegalEntity[0].HrMappingProfile='LegalEntity'
  assert.equal((await previewDeps()).length,2)
  limited=true
  assert.deepEqual((await previewDeps()).map(r=>r.type),['LegalEntity'])
  await applyDeps([legal,unit],403)
  assert.equal(writes,preflight)
  await applyDeps([legal],200)
  assert.equal(relations.length,1)
  assert.equal(relations[0]._destinationId,11)
  limited=false
  console.log('OK: binding conflict and restricted dependency preflight')
  console.log('OK: migration, missing info, attribution, dry run, rehire, cancellation, alias import, duplicate resolution, diagnostics')
  assert.deepEqual(errors,[])
  assert(!serverError)
  console.log('OK: clean deployment, widget ZIPs, existing class, mandatory field, domain, grants, stale plan, retry and journal')
}catch(e){if(serverError)throw serverError;console.log(logs.slice(-900));throw e}
finally{
  await browser?.close()
  fixture.close()
  proxy.close()
  if(service.exitCode===null){const closed=once(service,'exit');service.kill();await closed}
  if(mock.exitCode===null){const closed=once(mock,'exit');mock.kill();await closed}
}
