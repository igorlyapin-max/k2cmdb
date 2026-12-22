// Isolated REST fixture: no requests to a real CMDBuild or HR installation.
import assert from 'node:assert/strict'
import {reviewScenarios,mergeRegressions} from './review-scenarios.mjs'
import {spawn,spawnSync} from 'node:child_process'
import {once} from 'node:events'
import {createRequire} from 'node:module'
import {randomBytes} from 'node:crypto'
import {mkdtemp,readFile,rm} from 'node:fs/promises'
import {createServer,request} from 'node:http'
import {resolve} from 'node:path'
import {DatabaseSync} from 'node:sqlite'
import {tmpdir} from 'node:os'
import {setTimeout as delay} from 'node:timers/promises'
const dotnet=process.env.DOTNET||'dotnet'
const output=resolve('src/K2/bin/Debug/net10.0')
const deps=JSON.parse(await readFile(resolve(output,'K2.deps.json'),'utf8'))
assert(Object.keys(deps.libraries).some(k=>k.startsWith('Microsoft.Data.Sqlite.Core/')),
  'K2.dll без SQLite. Перед smoke нужна актуальная сборка K2 и Mock.')
const {chromium}=createRequire(import.meta.url)('playwright')
const classes={},attributes={},cards={},domains={},components={'custompages':[],'components/widget':[]}
const grants={admin_classes_modify:true,admin_domains_modify:true,admin_uicomponents_modify:true}
let failAt='',failAfterWrite='',writes=0,serverError,limited=false
const relations=[]
const allowedClasses=['Staff','K2Person','QAJob','QALegalEntity','QAManagerialUnit']
function add(c){
  const name=c.name
  assert(allowedClasses.includes(name),'Неожиданный класс CMDBuild: '+name)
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
    if(group==='domains'&&kind==='attributes')return send(name==='QARole'?[{name:'Role',active:true,writable:true,_can_read:true}]:[])
    if(group==='domains'&&kind==='relations'&&id){
      const link=relations.find(l=>String(l._id)===id)
      if(!link)return res.writeHead(404).end()
      const tag='"'+link._beginDate+'"'
      if(req.method==='GET'){if(!link.noTag)res.setHeader('ETag',tag);return send(link)}
      if(req.headers['if-match']!==tag)return res.writeHead(412).end()
      if(req.method==='DELETE'){
        if(name==='QARole')Object.assign(relations.find(l=>l._id===8911),{Role:'changed',_beginDate:'external'})
        relations.splice(relations.indexOf(link),1)
        return res.writeHead(204).end()
      }
      let text=''
      for await(const data of req)text+=data
      Object.assign(link,JSON.parse(text),{_beginDate:String(++writes)})
      if(path===failAfterWrite)return res.writeHead(503).end()
      return send(link)
    }
    const schema=kind!=='cards'&&kind!=='relations'
    if(req.method!=='GET'||group==='classes'&&!name)assert.equal(req.headers['cmdbuild-view'],schema?'admin':undefined,path)
    const collection=components[path]|| (group==='classes'?(kind==='attributes'?attributes[name]:kind==='cards'?cards[name]:name?classes[name]:Object.values(classes)):
      name?domains[name]:Object.values(domains))
    assert(collection,'Unexpected request '+path)
    if(req.method==='GET'&&path.endsWith('/relations'))return send(relations.flatMap(l=>{
      if(l._sourceType===name&&String(l._sourceId)===id)return [{...l,_direction:'direct'}]
      return l._destinationType===name&&String(l._destinationId)===id?[{...l,_direction:'inverse',_sourceId:l._destinationId,
        _sourceType:name,_destinationType:l._sourceType,_destinationId:l._sourceId}]:[]
    }))
    if(kind==='cards'&&id){
      const row=collection.find(c=>String(c._id)===id)
      const tag='"'+row?._beginDate+'"'
      if(req.method==='GET'){if(!row?.noTag)res.setHeader('ETag',tag);return send(row)}
      if(req.headers['if-match']!==tag)return res.writeHead(412).end()
    }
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
      const row=id?collection.find(c=>String(c._id)===id):{_id:collection.length+1,IsInactive:false,HrRobotExcluded:false,InactiveReason:null}
      if(!id)collection.push(row)
      Object.assign(row,obj,{_type:name,_beginDate:String(writes)})
      if('Owner' in obj)relations.find(l=>l._type==='QARef'&&l._sourceId===row._id)._destinationId=obj.Owner
      if(path===failAfterWrite){res.writeHead(503);return res.end()}
      return send(row)
    }
    assert.equal(req.method,'PUT')
    send(classes[name]=obj)
  }catch(err){serverError=err;res.writeHead(500).end()}
})
const prefix='/cmdbuild/k2cmdb/'
let backend
const proxy=createServer((req,res)=>{
  if(!req.url.startsWith(prefix))return res.writeHead(404).end()
  const upstream=request(backend+'/'+req.url.slice(prefix.length),{method:req.method,headers:req.headers},r=>{
    res.writeHead(r.statusCode,r.headers)
    r.pipe(res)
  })
  upstream.on('error',()=>res.writeHead(502).end())
  req.pipe(upstream)
})
const dir=await mkdtemp(tmpdir()+'/k2-schema-')
const dbPath=resolve(dir,'k2cmdb.db'),authDir=resolve(dir,'auth')
const baseEnv={HOME:dir,PATH:process.env.PATH,ASPNETCORE_ENVIRONMENT:'Development',ASPNETCORE_URLS:'http://127.0.0.1:0'}
const k2Env={...baseEnv,Storage__Path:dbPath,Auth__StateDir:authDir,Worker__Enabled:'false'}
const children=[]
let logs='',browser,db
const one=(sql,...params)=>db.prepare(sql).get(...params)
const all=(sql,...params)=>db.prepare(sql).all(...params)
const setting=name=>JSON.parse(one('SELECT value FROM Settings WHERE name=?',name).value)
async function startService(name,env){
  const child=spawn(dotnet,['bin/Debug/net10.0/'+name+'.dll'],{cwd:resolve('src',name),env})
  children.push(child)
  await once(child,'spawn')
  let startup=''
  child.stdout.on('data',d=>{if(!backend)startup+=d;logs=(logs+d).slice(-4000)})
  child.stderr.on('data',d=>logs=(logs+d).slice(-4000))
  // Only contact a port announced by our own child, never a pre-existing listener.
  for(let i=0;i<150;i++){
    if(child.exitCode!==null||child.signalCode)throw Error(name+' stopped during startup')
    const url=startup.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)\b/)?.[1]
    if(url&&await fetch(url+'/health').then(r=>r.ok).catch(()=>false))return url
    await delay(100)
  }
  throw Error(name+' did not start')
}
try{
  const init=spawnSync(dotnet,[resolve(output,'K2.dll'),'--init-db'],{
    cwd:dir,env:k2Env,encoding:'utf8',timeout:15000})
  if(init.status!==0){
    try{
      db=new DatabaseSync(dbPath,{readOnly:true})
      console.error('SQLite after --init-db:',one('PRAGMA journal_mode'),one('PRAGMA quick_check'),one('PRAGMA user_version'))
    }catch(err){console.error('SQLite unavailable:',err.message)}
    throw Error('--init-db failed: '+(init.stderr?.trim()||init.error?.message||init.status))
  }
  assert.equal(JSON.parse(init.stdout.trim().split('\n').at(-1)).status,'initialized')
  db=new DatabaseSync(dbPath,{timeout:5000})
  assert.equal(one('PRAGMA user_version').user_version,2)
  assert.equal(one('PRAGMA journal_mode').journal_mode,'wal')
  assert.equal(one('SELECT COUNT(*) AS n FROM EntityMappings').n,0)
  assert.equal(setting('Enabled'),false)
  assert.equal(setting('DryRun'),true)
  console.log('OK: --init-db, clean SQLite, WAL and safe defaults')
  fixture.listen(0,'127.0.0.1')
  await once(fixture,'listening')
  proxy.listen(0,'127.0.0.1')
  await once(proxy,'listening')
  const origin='http://127.0.0.1:'+proxy.address().port
  const hr=await startService('Mock',baseEnv)
  backend=await startService('K2',{...k2Env,HR__Url:hr,HR__ExpectedCompanies:'1,2,3',HR__CacheMinutes:'0',
    AD__ManagerGids:'E1',Worker__TestDate:'2026-01-05',CMDB__WorkerUser:'fixture',CMDB__WorkerPassword:'fixture',CMDB__VerifiedIfMatch:'true',
    Access__Operators:'op',Access__Companies__op:'1',PublicOrigin:origin,CMDB__Url:'http://127.0.0.1:'+fixture.address().port+'/cmdbuild'})
  browser=await chromium.launch({headless:true,executablePath:process.env.CHROME||'/usr/bin/google-chrome'})
  const page=await browser.newPage()
  page.setDefaultTimeout(10000)
  const errors=[]
  page.on('pageerror',e=>errors.push(e.message))
  await page.context().addCookies([{name:'CMDBuild-Authorization',value:'fixture',url:origin}])
  await page.goto(origin+prefix+'?admin')
  const call=async(path,body,expected=200,method=body?'POST':'GET')=>{
    const [status,data]=await page.evaluate(async({path,body,method})=>{
      const r=await fetch('api/v1/'+path,{method,headers:{'X-K2':'1','Content-Type':'application/json'},body:JSON.stringify(body)})
      return [r.status,await r.json()]
    },{path,body,method})
    assert.equal(status,expected,path+' '+data.title)
    return data
  }
  const password=await readFile(authDir+'/bootstrap-admin-password.txt','utf8'),next=randomBytes(24).toString('hex')
  await call('auth/login',{login:'admin',password})
  await call('auth/password',{password,newPassword:next})
  await call('auth/login',{login:'admin',password:next})
  assert.equal((await call('schema/status')).installed,false)
  await page.reload()
  const button=name=>page.getByRole('button',{name,exact:true})
  const select=name=>page.getByRole('combobox',{name,exact:true})
  for(const [mode,count] of [['all',8],['org',4],['minimal',1],['custom',1]]){
    await select('Шаблон').selectOption(mode)
    assert.equal(await page.locator('.entity input[placeholder="Поиск по имени или описанию"]').count(),count)
  }
  await select('Физическое лицо').selectOption('create')
  await select('Сотрудник').selectOption('existing')
  const emp=page.locator('.entity').filter({hasText:'EmployeeGID'}).first()
  await emp.locator('input').first().fill('Staff')
  await emp.locator('summary').first().click()
  await emp.locator('details input').first().fill('Archived')
  await page.getByText('Домены связей',{exact:true}).click()
  await page.locator('details[open] select').selectOption('create')
  const preview=button('Проверить схему'),apply=button('Развернуть схему')
  await preview.click()
  await apply.waitFor()
  assert.equal(writes,0)
  assert.equal(one('SELECT COUNT(*) AS n FROM MappingSchema').n,0)
  page.on('dialog',d=>d.accept())
  await apply.click()
  await page.getByText('Схема развёрнута',{exact:true}).waitFor()
  assert.equal(cards.Staff[0].Description,'Ручная карточка')
  assert.deepEqual(classes.Staff.widgets.map(w=>w._type),['Prior','K2Import'])
  assert.deepEqual(classes.K2Person.widgets.map(w=>w._type),['K2Import','K2ResourceTransfer'])
  assert.deepEqual(Object.keys(classes).sort(),['K2Person','Staff'])
  assert.deepEqual(attributes.K2Person.map(a=>a.name).sort(),
    ['Description','HrExternalId','HrRobotExcluded','IdClass','InactiveReason','IsInactive'])
  assert.deepEqual(Object.keys(domains),['K2EmployeeToPerson'])
  assert.equal(domains.K2EmployeeToPerson.destination,'K2Person')
  assert.equal(one("SELECT Flag FROM EntityMappings WHERE EntityType='Employee'").Flag,'Archived')
  assert.equal(one("SELECT DomainName FROM RelationMappings WHERE EntityType='Employee' AND TargetType='Person'").DomainName,'K2EmployeeToPerson')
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
  attributes.Staff.pop()
  assert.equal(writes,before)
  config.entities.Position={className:'QAJob',label:'Единица',flag:'IsInactive',reason:'InactiveReason',links:{}}
  q.createClasses.push('QAJob')
  const start=async()=>{const {id}=await call('schema/preview',q);assert(id);return {id}}
  const stale=await start()
  const draft={...profile,rules:[{...profile.rules[0],transform:'trim'}]}
  const published=await call('mapping/profiles/Employee',draft,200,'PUT')
  assert.equal(published.version,1)
  await call('mapping/profiles/Employee',draft,409,'PUT')
  assert.deepEqual(all("SELECT Version,IsCurrent FROM MappingVersions WHERE EntityType='Employee' ORDER BY Version")
    .map(r=>[r.Version,r.IsCurrent]),[[0,0],[1,1]])
  assert.equal(one("SELECT Transform FROM AttributeMappings WHERE EntityType='Employee' AND Version=1").Transform,'trim')
  await call('schema/apply',stale,409)
  assert.equal(writes,before)
  failAt='HrRobotExcluded'
  const interrupted=await call('schema/apply',await start())
  assert.equal(interrupted.state,'failed')
  assert.equal((await call('schema/config')).entities.Position,undefined)
  assert.equal(one("SELECT * FROM EntityMappings WHERE EntityType='Position'"),undefined)
  assert.equal(one('SELECT State FROM SchemaDeployments WHERE Id=?',interrupted.id).State,'failed')
  failAt=''
  const ticket=await start()
  assert.equal((await call('schema/apply',ticket)).state,'done')
  await call('schema/apply',ticket,409)
  const deployments=await call('schema/deployments')
  assert.equal(deployments.length,3)
  for(const run of deployments){
    assert.equal(one('SELECT State FROM SchemaDeployments WHERE Id=?',run.id).State,run.state)
    assert.deepEqual(all('SELECT Step FROM SchemaDeploymentSteps WHERE DeploymentId=? ORDER BY Ordinal',run.id).map(r=>r.Step),run.completed)
  }
  const mapping=await call('mapping/profiles')
  assert.deepEqual(mapping.versions,[profile])
  assert.deepEqual(mapping.profiles.Employee,published)
  console.log('OK: SQL mappings, archived profile, stale plan, failed deployment and retry')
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
  const bound=(n,key)=>({_id:n,_type:'K2Person',_beginDate:'1',Description:'Старая запись',HrExternalId:key,HrRobotExcluded:false,IsInactive:false,InactiveReason:null})
  cards.K2Person.push(bound(1,'F1'))
  const scenario=async Scenario=>{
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
  assert.equal(one("SELECT source FROM IdentitySources WHERE legal='1'").source,'SAP')
  const alias=key=>one('SELECT * FROM IdentityAliases JOIN PersonIdentities USING(PrimaryGID) WHERE PersonGID=?',key)
  const cases=()=>all('SELECT * FROM OffboardingCases ORDER BY rowid')
  assert.equal((await call('identity/migrate',{})).writes,1)
  assert.equal((await call('identity/migrate',{})).writes,0)
  assert.equal(alias('F1').MatchStatus,'Incomplete')
  const dry=await call('sync/run',{})
  assert.equal(dry.warnings,1)
  assert.equal(one('SELECT dry FROM SyncRuns WHERE runId=?',dry.runId).dry,1)
  assert.equal(one('SELECT COUNT(*) AS n FROM EmploymentObservations').n,0)
  assert.equal(one('SELECT COUNT(*) AS n FROM Checkpoints').n,0)
  await call('sync/settings',{Enabled:true,DryRun:false},200,'PUT')
  assert.equal(setting('Enabled'),true)
  assert.equal(setting('DryRun'),false)
  await scenario('base')
  await call('sync/run',{})
  assert.equal(alias('F1').PhysicalGID,'PH1')
  assert.equal(one("SELECT Employee FROM ObservedJobs WHERE owner='F1'").Employee,'E1')
  assert(one("SELECT value FROM Checkpoints WHERE name='lastScan'").value)
  const tab=await call('catalog/search',{type:'Employee',term:'0000002'})
  assert.equal(tab.items[0].id,'E2')
  await scenario('dismiss')
  await call('sync/run',{})
  assert.equal(cards.K2Person[0].IsInactive,true)
  assert.equal(cases()[0].CaseStatus,'Waiting')
  assert.equal(one('SELECT state FROM OperationBatches WHERE id=?',cases()[0].MarkId).state,'Completed')
  await scenario('rehire')
  await call('sync/run',{})
  assert.equal(cards.K2Person.length,1)
  assert.equal(cards.K2Person[0].IsInactive,false)
  assert.equal(cases()[0].CaseStatus,'Cancelled')
  assert.equal(alias('F203').PersonCard,'1')
  assert.equal(one('SELECT COUNT(*) AS n FROM IdentityAliases').n,2)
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
  assert.equal(alias('F203').MatchMethod,'Manual')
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
  assert.equal(one('SELECT COUNT(*) AS n FROM IdentityAliases').n,3)
  const resetPeople=()=>{
    db.exec(`BEGIN IMMEDIATE;
      DELETE FROM IdentityMerges;
      DELETE FROM SubstitutionCases;
      DELETE FROM OffboardingCases;
      DELETE FROM OperationBatches;
      DELETE FROM IdentityAliases;
      DELETE FROM PersonIdentities;
      DELETE FROM EmploymentObservations;
      DELETE FROM Conflicts;
      COMMIT;`)
    cards.K2Person.length=0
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
  const merged=await call('identity/confirm',mergeBoth)
  const observed=k=>all('SELECT Person FROM ObservedJobs WHERE owner=? ORDER BY Person',k).map(r=>r.Person)
  assert.equal(one("SELECT AbsorbedBy FROM EmploymentObservations WHERE RecordKey='F1'").AbsorbedBy,'F32')
  assert.deepEqual(observed('F1'),[])
  assert.deepEqual(observed('F32'),['F1','F32'])
  await call('identity/confirm',mergeBoth,409)
  await call('sync/run',{})
  assert.equal(cases().length,0)
  await scenario('dismiss')
  await call('sync/run',{})
  assert.equal(cards.K2Person[1].IsInactive,false)
  assert.deepEqual(observed('F32'),['F32'])
  assert.equal(one('SELECT state FROM IdentityMerges JOIN OperationBatches USING(id) WHERE id=?',merged.operation).state,'Completed')
  resetPeople()
  await scenario('base')
  await call('sync/run',{})
  await scenario('dismiss')
  await call('sync/run',{})
  const oldCase=cases()[0]
  db.prepare('UPDATE OffboardingCases SET WaitUntil=? WHERE CaseId=?').run('2026-01-06',oldCase.CaseId)
  cards.K2Person.push(bound(2,'F999'))
  const mergeWaiting=await proposal('F1','F999')
  const noWrites=writes
  await call('identity/confirm',{...mergeWaiting,cancelWaiting:false},409)
  const reason=cards.K2Person[0].InactiveReason
  cards.K2Person[0].InactiveReason+=' manual'
  await call('identity/confirm',mergeWaiting,409)
  assert.equal(writes,noWrites)
  cards.K2Person[0].InactiveReason=reason
  const cancelled=await call('identity/confirm',mergeWaiting)
  assert.equal(cases()[0].CaseStatus,'Cancelled')
  assert.equal(cards.K2Person[0].IsInactive,false)
  assert.equal(cards.K2Person[0].InactiveReason,null)
  assert.equal(one("SELECT state FROM OperationItems WHERE batch=? AND card='1'",cancelled.operation).state,'Completed')
  assert.equal(cases().length,1)
  await call('sync/run',{})
  const interruptedCase=cases()[1]
  assert.equal(interruptedCase.WaitUntil,'2026-03-06')
  assert.equal(interruptedCase.CaseStatus,'Waiting')
  assert.equal(cards.K2Person[1].IsInactive,true)
  // Once a transfer has started the case must not be cancelled automatically.
  db.prepare("UPDATE OffboardingCases SET CaseStatus='Processing' WHERE CaseId=?").run(interruptedCase.CaseId)
  await scenario('base')
  assert.equal((await call('sync/run',{})).conflicts,1)
  assert.equal(cases()[1].CaseStatus,'Processing')
  assert.equal(cards.K2Person[1].IsInactive,true)
  assert(one("SELECT 1 FROM Conflicts WHERE code='ReturnAfterDismissal' AND id='2'"))
  resetPeople()
  await scenario('base')
  await call('sync/run',{})
  await scenario('dismiss')
  await call('sync/run',{})
  cards.K2Person.push(bound(2,'F32'))
  await call('identity/confirm',await proposal('F1','F32'))
  await call('sync/run',{})
  assert.deepEqual(cases().map(c=>c.CaseStatus),['Cancelled'])
  assert.equal(cards.K2Person[1].IsInactive,false)
  resetPeople()
  await scenario('base')
  await call('sync/run',{})
  cards.K2Person.push(bound(2,'F32'))
  const interruptedMerge=await proposal('F32','F1')
  // The fixture commits the duplicate exclusion, but the response is lost.
  failAfterWrite='classes/K2Person/cards/2'
  await call('identity/confirm',interruptedMerge,409)
  failAfterWrite=''
  const retry=one('SELECT id,state FROM IdentityMerges JOIN OperationBatches USING(id)')
  assert.equal(retry.state,'RetryPending')
  assert.equal(cards.K2Person[1].HrRobotExcluded,true)
  assert.equal(alias('F32'),undefined)
  const afterFailure=writes
  await call('jobs/'+retry.id+'/pause?admin=1',{})
  await scenario('dismiss')
  assert.equal((await call('sync/run',{})).conflicts,1)
  assert.equal(cases().length,0)
  await call('identity/confirm',interruptedMerge,409)
  assert.equal(one('SELECT COUNT(*) AS n FROM IdentityMerges').n,1)
  await call('jobs/'+retry.id+'/resume?admin=1',{})
  for(let i=0;i<100&&one('SELECT state FROM OperationBatches WHERE id=?',retry.id).state!=='Completed';i++)await delay(100)
  assert.equal((await call('jobs/'+retry.id+'?admin=1')).state,'Completed')
  assert.equal(alias('F32').PrimaryGID,'F1')
  assert.equal(writes,afterFailure)
  for(const [section,heading] of Object.entries({'Увольнения':'Кейсы увольнения','Замещения':'Замещения сотрудников',
    'Конфликты':'Конфликты сверки','Состояние системы':'Состояние системы','Задания':'Задания робота'})){
    await button(section).click()
    await page.getByRole('heading',{name:heading,exact:true}).waitFor()
  }
  await page.locator('.records-grid tr').filter({hasText:retry.id}).getByRole('button',{name:'Открыть'}).click()
  await page.locator('.job-view[data-state="Completed"]').waitFor()
  await call('sync/settings',{Enabled:'false'},422,'PUT')
  console.log('OK: admin navigation and completed job detail')
  console.log('OK: stale group, observation union, waiting restart, active alias, merge barrier and recovery')
  await reviewScenarios({cards,attributes,domains,relations,call,one,all,db,page,button,resetPeople,scenario,
    bound,alias,cases,edge,add,allowedClasses,fail:path=>{failAfterWrite=path}})
  resetPeople()
  await scenario('base')
  for(const type of ['LegalEntity','ManagerialUnit']){
    const className='QA'+type
    config.entities[type]={className,label:type,flag:'IsInactive',reason:'InactiveReason',links:{}}
    q.createClasses.push(className)
    const domain='QAPositionTo'+type
    config.entities.Position.links[type]=domain
    q.createDomains.push(domain)
  }
  assert.equal((await call('schema/apply',await start())).state,'done')
  cards.QAJob.push({_id:10,_type:'QAJob',HrExternalId:'P1'})
  cards.QALegalEntity.push({_id:11,_type:'QALegalEntity',HrExternalId:'1'})
  relations.push({_type:'QAPositionToLegalEntity',_sourceType:'QAJob',_sourceId:10,_destinationId:12,_is_direct:true})
  const dep={type:'Position',cardId:'10',id:'P1'}
  const previewDeps=()=>call('import/dependencies/preview',dep)
  const applyDeps=(selected,status)=>call('import/dependencies/apply',{...dep,selected},status)
  const legal='LegalEntity:1',unit='ManagerialUnit:M1'
  const preflight=writes
  assert.equal((await previewDeps()).find(r=>r.type==='LegalEntity').state,'Конфликт')
  await applyDeps([legal],409)
  relations.pop()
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
  const audit=await call('audit/schema',{})
  assert(audit.steps.some(s=>s.state==='unused'))
  resetPeople()
  await scenario('base')
  await call('sync/run',{})
  await scenario('successor')
  await call('sync/run',{})
  assert.equal(cases()[0].CaseStatus,'Transferred')
  cards.K2Person[0]._beginDate='manual'
  cards.K2Person[0].Notes='Сохранить'
  await scenario('rehire')
  await call('sync/run',{})
  assert.equal(cases()[0].CaseStatus,'Returned')
  assert.equal(cards.K2Person[0].Notes,'Сохранить')
  assert.equal(cards.K2Person[0].IsInactive,false)
  assert.equal(one("SELECT Employee FROM ObservedJobs WHERE owner='F1'").Employee,'E234')
  console.log('OK: previously transferred person can start new employment')
  const extra={...q,fields:[{type:'Position',source:'LegalEntity',target:'CompanyCode',create:true}]}
  const install=await call('schema/preview',extra)
  assert(install.id,JSON.stringify(install.steps.filter(r=>r.state==='conflict')))
  assert.equal((await call('schema/apply',{id:install.id})).state,'done')
  assert.equal((await call('schema/preview',extra)).id,null)
  assert((await call('mapping/profiles')).profiles.Position.rules.some(r=>r.target==='CompanyCode'))
  const manual=id=>({...bound(id,null),_type:'K2Person',_can_update:true,Description:'Общее имя'})
  cards.K2Person.push(manual(80),manual(81),manual(82))
  cards.K2Person.at(-1).HrExternalId='F5'
  const run=await call('audit/data',{},202)
  for(let i=0;i<130&&one('SELECT state FROM AuditRuns WHERE id=?',run.id).state!=='Completed';i++)await delay(100)
  const findings=await call('audit/findings?kind=Pair')
  const pair=findings.items.find(x=>x.card==='81'&&x.other==='80')
  assert(pair,JSON.stringify(findings))
  await call('audit/dismiss',{id:pair.id,fingerprint:pair.fingerprint})
  assert.equal((await call('audit/findings?state=rejected')).total,1)
  await button('Аудит данных').click()
  await page.locator('.audit-grid tr').filter({hasText:'Общее имя'}).first().waitFor()
  await page.locator('.audit-grid button').filter({hasText:'Объединить'}).first().click()
  await button('Подтвердить объединение').waitFor()
  assert(await button('Подтвердить объединение').isEnabled())
  const mergeInput={className:'K2Person',ids:['80','81','82'],primary:'80'}
  const stalePreview=await call('merge/preview',mergeInput)
  cards.K2Person.at(-1)._beginDate='modified'
  await call('merge/apply',{token:stalePreview.token,confirm:true},409)
  domains.QAOwner={name:'QAOwner',active:true,cardinality:'N:N',targetEditable:true,sourceEditable:true}
  function edge(id,owner,other,inverse=false){
    return {_id:id,_type:'QAOwner',_beginDate:'1',_can_update:true,_can_delete:true,
      _sourceId:inverse?other:owner,_sourceType:inverse?'Staff':'K2Person',
      _destinationId:inverse?owner:other,_destinationType:inverse?'K2Person':'Staff'}
  }
  relations.push(edge(601,81,1),edge(602,82,2,true),edge(603,82,1))
  relations.at(-1)._can_delete=false
  assert.equal((await call('merge/preview',mergeInput)).token,null)
  relations.at(-1)._can_delete=true
  domains.QARef={name:'QARef',active:true,cardinality:'N:1',sourceEditable:true}
  attributes.Staff.push({name:'Owner',type:'reference',direction:'direct',domain:'QARef',active:true,writable:true,_can_read:true,_can_update:true})
  cards.Staff.push({_id:100,_type:'Staff',_beginDate:'1',_can_update:true,Owner:82})
  relations.push({...edge(604,82,100,true),_type:'QARef'})
  const approved=await call('merge/preview',mergeInput)
  assert(approved.token,JSON.stringify(approved.issues))
  failAfterWrite='classes/K2Person/cards/82'
  const mergeTask=await call('merge/apply',{token:approved.token,confirm:true},202)
  for(let i=0;i<70&&one('SELECT state FROM OperationBatches WHERE id=?',mergeTask.id).state!=='RetryPending';i++)await delay(100)
  failAfterWrite=''
  assert.equal(cards.K2Person.find(c=>c._id===82).HrExternalId,null)
  assert.equal((await call('catalog/search',{type:'Person',term:'F5'})).items.find(i=>i.id==='F5').importStatus,'Conflict')
  const partialWrites=writes
  await call('jobs/'+mergeTask.id+'/retry?admin=1',{})
  for(let i=0;i<110&&one('SELECT state FROM OperationBatches WHERE id=?',mergeTask.id).state!=='Completed';i++)await delay(100)
  const done=await call('jobs/'+mergeTask.id+'?admin=1')
  assert.equal(done.state,'Completed',JSON.stringify(done))
  assert.equal(writes,partialWrites+3)
  assert.equal(cards.K2Person.find(c=>c._id===80).HrExternalId,'F5')
  assert.deepEqual(relations.filter(l=>l._type==='QAOwner').map(l=>[l._sourceId,l._destinationId]),[[80,1],[2,80]])
  assert.equal(cards.Staff.at(-1).Owner,80)
  assert(cards.K2Person.slice(-2).every(c=>c.HrRobotExcluded&&c.IsInactive&&c.InactiveReason.includes('80')))
  console.log('OK: audit, dismissal of a pair, 3-card merge, deduplication and both relation directions')
  cards.K2Person.push(manual(83),{...manual(84),noTag:true})
  const guarded=await call('merge/preview',{...mergeInput,ids:['83','84'],primary:'83'})
  assert(guarded.warnings.length)
  const manualJob=await call('merge/apply',{token:guarded.token,confirm:true},202)
  const review='jobs/'+manualJob.id+'/reconcile?admin=1'
  for(let i=0;i<70&&one('SELECT state FROM OperationBatches WHERE id=?',manualJob.id).state!=='RequiresReview';i++)await delay(100)
  assert.equal((await call(review,{})).complete,false)
  Object.assign(cards.K2Person.at(-1),guarded.steps.at(-1).patch,{_beginDate:'manual'})
  const verify=await call(review,{})
  assert.equal(verify.complete,true)
  await call(review,{action:'continue',confirm:true,token:verify.token})
  for(let i=0;i<70&&one('SELECT state FROM OperationBatches WHERE id=?',manualJob.id).state!=='Completed';i++)await delay(100)
  assert.equal((await call('jobs/'+manualJob.id+'?admin=1')).state,'Completed')
  console.log('OK: missing ETag stops writes, manual verification closes the plan')
  db.exec(`WITH RECURSIVE counts(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM counts WHERE x<501)
    INSERT INTO OperationBatches(id,kind,actor,people,fromId,toId,context,total,state,created,updated)
    SELECT 'old-'||x,'Manual','operator','K2Person','1','2','{}',0,'Completed','2099','2099' FROM counts`)
  assert.equal((await call('jobs?admin=1&start=501&limit=1')).length,1)
  assert.equal((await call('jobs?admin=1&q='+manualJob.id))[0].id,manualJob.id)
  const types=Object.keys((await call('schema/catalog')).types)
  assert.equal(types.length,8)
  for(const type of types.filter(t=>!config.entities[t])){
    const className='K2Test'+type
    allowedClasses.push(className)
    config.entities[type]={className,label:type,flag:'IsInactive',reason:'InactiveReason',links:{},full:true}
    q.createClasses.push(className)
  }
  const full=await call('schema/preview',q)
  assert(full.id,JSON.stringify(full.steps.filter(s=>s.state==='conflict')))
  assert.equal((await call('schema/apply',{id:full.id})).state,'done')
  const batches=[]
  for(const [n,type] of types.entries()){
    const {className,flag,reason}=config.entities[type]
    const ids=[String(501+n*2),String(502+n*2)]
    for(const key of ids){
      const card={...manual(Number(key)),_type:className,[flag]:false,[reason]:null}
      for(const field of attributes[className])if(!(field.name in card))card[field.name]=null
      cards[className].push(card)
    }
    const plan=await call('merge/preview',{className,ids,primary:ids[0]})
    assert(plan.token,JSON.stringify([type,plan.issues]))
    batches.push((await call('merge/apply',{token:plan.token,confirm:true},202)).id)
  }
  for(let i=0;i<150&&batches.some(id=>one('SELECT state FROM OperationBatches WHERE id=?',id).state!=='Completed');i++)await delay(100)
  for(const id of batches)assert.equal((await call('jobs/'+id+'?admin=1')).state,'Completed',id)
  console.log('OK: complete test profiles and consolidation in all eight classes')
  await mergeRegressions({cards,domains,manual,edge,relations,call,one,page,button})
  assert.deepEqual(errors,[])
  assert(!serverError)
  assert.deepEqual(Object.keys(classes).sort(),[...allowedClasses].sort())
  assert.deepEqual(all('PRAGMA foreign_key_check'),[])
  assert.equal(one('PRAGMA quick_check').quick_check,'ok')
  console.log('OK: clean deployment, widget ZIPs, existing class, mandatory field, domain, grants, stale plan, retry and journal')
}catch(e){if(serverError)throw serverError;console.log(logs.slice(-900));throw e}
finally{
  await browser?.close()
  for(const child of children.reverse()){
    if(!child.pid||child.exitCode!==null||child.signalCode)continue
    const closed=once(child,'exit')
    child.kill()
    await closed
  }
  fixture.close()
  proxy.close()
  db?.close()
  await rm(dir,{recursive:true,force:true})
}
