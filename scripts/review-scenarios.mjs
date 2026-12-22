import assert from 'node:assert/strict'
import {readFile} from 'node:fs/promises'
import {setTimeout as delay} from 'node:timers/promises'

async function until(test){
  for(let n=0;n<120;n++){
    if(test())return
    await delay(100)
  }
  assert.fail('Не выполнено: '+test)
}

export async function reviewScenarios({cards,attributes,domains,relations,call,one,db,page,button,resetPeople,scenario,
  bound,alias,cases,add,allowedClasses,fail}){
  const sync=async state=>{await scenario(state);return call('sync/run',{})}
  resetPeople()
  assert((await sync('info-second-error')).infoUnavailable)
  assert.equal(alias('F34'),undefined)
  assert.equal(alias('F1').PhysicalGID,'')
  await sync('base')
  await sync('dismiss')
  const untilDate=cases()[0].WaitUntil
  await sync('corrected')
  const evidence=one('SELECT * FROM DismissalEvidence')
  assert(evidence.confirmedAt)
  assert.equal(JSON.parse(evidence.jobs)[0].last,'2026-01-03')
  assert.equal(cases()[0].WaitUntil,untilDate)
  await sync('corrected-successor')
  assert.equal(cases()[0].CaseStatus,'Manual')
  assert(!one("SELECT id FROM OperationBatches WHERE kind='Transfer'"))
  resetPeople()
  await sync('base')
  await sync('successor')
  await sync('corrected-successor')
  assert.equal(cases()[0].Review,'DecisionCorrected')
  const path='offboarding/'+cases()[0].CaseId+'/resolve'
  const stale=await call(path,{})
  cards.K2Person[0]._beginDate='v-new'
  await call(path,{confirm:true,token:stale.token},409)
  await button('Увольнения').click()
  await button('Сверить решение').click()
  await until(()=>!cases()[0].Review)
  await sync('corrected-successor')
  assert(!cases()[0].Review)
  assert.equal(cases()[0].CaseStatus,'Transferred')
  resetPeople()
  await sync('base')
  await sync('dismiss')
  cards.K2Person[0].InactiveReason='Изменено вручную'
  await sync('rehire')
  assert.equal(cases()[0].Review,'ReturnAfterDismissal')
  const resolve='offboarding/'+cases()[0].CaseId+'/resolve'
  await call(resolve,{token:(await call(resolve,{})).token,confirm:true})
  assert.equal(cases()[0].CaseStatus,'Cancelled')
  assert.equal(cards.K2Person[0].InactiveReason,'Изменено вручную')
  console.log('OK: second Employee.Info packet failed, corrected dismissal, administrative resolution, manual reason')

  resetPeople()
  const cls='K2TestBusinessObject'
  allowedClasses.push(cls)
  add({name:cls})
  domains.K2Responsible={name:'K2Responsible',active:true,cardinality:'N:N',targetEditable:true,sourceEditable:true}
  for(let id=11;id<=14;id++){
    cards[cls].push({_id:id,_type:cls,_beginDate:'v1',HrRobotExcluded:false,Description:'resource '+id})
    relations.push({_id:id+300,_type:'K2Responsible',_sourceId:id,_sourceType:cls,_destinationType:'K2Person',
      _destinationId:id===14?2:1,_beginDate:'v1',_can_update:true})
  }
  cards.K2Person.push(bound(2,'F2'))
  await sync('base')
  const sub=await call('substitutions',{OriginalPersonGID:'F1',SubstitutePersonGID:'F2',SubstitutionStartDate:'2026-01-01',
    SubstitutionEndDate:'2099-01-01',PositionGID:'P1',Reason:'review'})
  fail('domains/K2Responsible/relations/312')
  await sync('dismiss')
  fail('')
  assert.equal(one("SELECT state FROM OperationBatches WHERE kind='Substitute'").state,'RetryPending')
  assert.deepEqual(relations.map(l=>l._destinationId),[2,2,1,2])
  Object.assign(relations[0],{_destinationId:3,_beginDate:'third'})
  await sync('rehire')
  assert.deepEqual(relations.map(l=>l._destinationId),[3,1,1,2])
  assert.equal(cards.K2Person[0].IsInactive,false)
  const back=one("SELECT * FROM OperationBatches WHERE kind='Return'")
  assert.equal(back.state,'RequiresReview')
  assert.equal(back.total,2)
  const review='jobs/'+back.id+'/reconcile?admin=1'
  assert.equal((await call(review,{})).cancel,false)
  Object.assign(relations[0],{_destinationId:1,_beginDate:'fixed'})
  const done=await call(review,{})
  assert(done.complete)
  await call(review,{action:'continue',confirm:true,token:done.token})
  await until(()=>one('SELECT CaseStatus FROM SubstitutionCases WHERE CaseId=?',sub.id).CaseStatus==='Closed')
  assert.deepEqual(relations.map(l=>l._destinationId),[1,1,1,2])
  resetPeople()
  relations.pop()
  await sync('base')
  fail('domains/K2Responsible/relations/312')
  await sync('successor')
  fail('')
  assert.equal(cases()[0].CaseStatus,'Processing')
  await sync('corrected-successor')
  assert.equal(cases()[0].Review,'InterruptedDecision')
  const interrupted='offboarding/'+cases()[0].CaseId+'/resolve'
  const reviewPartial=await call(interrupted,{})
  assert.equal(reviewPartial.resources.length,3)
  await call(interrupted,{token:reviewPartial.token,confirm:true})
  assert.equal(cases()[0].CaseStatus,'Manual')
  assert.equal(one("SELECT state FROM OperationBatches WHERE kind='Transfer'").state,'Cancelled')
  assert.deepEqual(relations.map(l=>l._destinationId),[2,2,1])
  relations.length=0
  console.log('OK: partial substitute, lost response, untouched assignment, third-party owner and manual resolution')

  resetPeople()
  await sync('base')
  cards.K2Person[0].Description='Ручное значение'
  const audit=async()=>{
    const run=await call('audit/data',{},202)
    await until(()=>one('SELECT state FROM AuditRuns WHERE id=?',run.id).state==='Completed')
    return (await call('audit/findings?kind=Drift')).items.find(i=>i.card==='1')
  }
  const drift=await audit()
  await call('audit/dismiss',{id:drift.id,fingerprint:drift.fingerprint})
  assert.equal(await audit(),undefined)
  await scenario('rename-person')
  assert.notEqual((await audit()).fingerprint,drift.fingerprint)
  db.exec('DELETE FROM AuditRejections')
  await scenario('base')

  const original=(await call('mapping/profiles')).profiles.Person
  const publish=(version,rules,status=200)=>call('mapping/profiles/Person',{...original,version,rules},status,'PUT')
  const rule={...original.rules[0],transform:'enum'}
  await publish(original.version,[{...rule,argument:'{}'}],422)
  await publish(original.version,[{...rule,argument:'{"value":42}'}],422)
  const active=await publish(original.version,[{...rule,argument:'{"Тестов0002 Анна Петровна":"Обновлено"}'}])
  cards.K2Person.push(bound(2,'F2'))
  const run=await sync('base')
  assert.equal(run.conflicts,1)
  assert.equal(cards.K2Person[0].Description,'Ручное значение')
  assert.equal(cards.K2Person[1].Description,'Обновлено')
  assert(one('SELECT code FROM Conflicts WHERE runId=?',run.runId).code.includes('Description'))
  const field={active:true,writable:true,_can_read:true,_can_create:true,_can_update:true,type:'string'}
  attributes.K2Person.push({...field,name:'lastName'},{...field,name:'Email',mandatory:true})
  const mapped=await publish(active.version,[...original.rules,{source:'LastName',target:'lastName'},{source:'Email',target:'Email'}])
  const params={id:'F5',type:'Person',className:'K2Person'}
  cards.K2Person.push({...bound(500,null),Description:'Тестов0005 Иван Петрович',Email:'review@example.invalid'})
  await call('import/preview',params,422)
  assert.equal((await call('import/candidates',{id:'F5'})).length,1)
  assert((await call('import/enrichment',{cardId:'500',id:'F5'})).token)
  const {fields}=await call('import/preview',{...params,card:{Email:'test@example.invalid'}})
  assert(fields.lastName&&fields.HrExternalId)
  const unbind={...params,id:'F1',cardId:'1',card:cards.K2Person[0]}
  const ticket=await call('import/unbind/preview',unbind)
  db.exec("INSERT INTO OperationBatches(id,kind,actor,people,fromId,toId,context,total,state,created,updated) VALUES('testlock','Manual','operator','K2Person','1','2','{}',0,'Paused','2099','2099')")
  await call('import/unbind/preview',{...unbind,token:ticket.token,confirm:true},409)
  await page.evaluate(({widget,fields})=>{
    let hook
    window.Ext={define:(name,options)=>{hook=options.listeners.afterrender}}
    ;(0,eval)(widget)
    const frame=document.createElement('iframe')
    frame.id='testFrame'
    document.body.append(frame)
    window.setCalls=[]
    const target={getData:()=>({_id:1,_type:'K2Person',HrExternalId:'F1'}),getId:()=>1,set:o=>window.setCalls.push(o)}
    hook({down:()=>({getEl:()=>({dom:frame})}),getTarget:()=>target,getFormMode:()=>'edit',on(){},fireEvent(){}})
    window.dispatchEvent(new MessageEvent('message',{origin:location.origin,source:frame.contentWindow,data:{action:'k2-fill',fields}}))
  },{widget:await readFile('ui/K2Import.js','utf8'),fields})
  assert.deepEqual(await page.evaluate(()=>window.setCalls),[fields])
  const frame=page.frameLocator('#testFrame')
  await frame.getByText(/Привязка занята/).waitFor()
  assert.equal(await frame.getByRole('button',{name:'Снять привязку'}).count(),0)
  await page.locator('#testFrame').evaluate(f=>f.remove())
  attributes.K2Person.splice(-2)
  await publish(mapped.version,original.rules)
  console.log('OK: drift fingerprint, isolated enum error, mandatory email, unbind lock and lowercase widget fields')
}

export async function mergeRegressions({cards,domains,manual,edge,relations,call,one,page,button}){
  async function trial(a,b){
    const plan=await call('merge/preview',{className:'K2Person',ids:[String(a),String(b)],primary:String(a)})
    assert(plan.token,JSON.stringify(plan.issues))
    const job=await call('merge/apply',{token:plan.token,confirm:true},202)
    const state=()=>one('SELECT state FROM OperationBatches WHERE id=?',job.id).state
    await until(()=>state()==='RequiresReview')
    return {plan,state,id:job.id,review:'jobs/'+job.id+'/reconcile?admin=1'}
  }
  domains.QARole={...domains.QAOwner,name:'QARole'}
  cards.K2Person.push(manual(911),manual(912))
  const keeper={...edge(8911,911,1),_type:'QARole',Role:'selected'}
  relations.push(keeper,{...edge(8912,912,1),_type:'QARole',Role:'selected'})
  const lost=await trial(911,912)
  assert.equal(keeper.Role,'changed')
  assert(!cards.K2Person.at(-1).IsInactive)
  assert.equal((await call(lost.review,{})).cancel,false)
  cards.K2Person.push(manual(901),{...manual(902),noTag:true})
  relations.push(edge(8902,902,1))
  const moved=await trial(901,902)
  relations.pop()
  relations.push(edge(8903,901,1))
  Object.assign(cards.K2Person.at(-1),moved.plan.steps.at(-1).patch,{_beginDate:'manual'})
  const result=await call(moved.review,{})
  assert(result.complete)
  assert.equal(result.rows.find(r=>r.action==='Move').relationId,'8903')
  await call(moved.review,{action:'continue',token:result.token,confirm:true})
  await until(()=>moved.state()==='Completed')

  cards.K2Person.push(manual(921),{...manual(922),noTag:true})
  const retry=await trial(921,922)
  const path='jobs/'+retry.id+'/replan?admin=1'
  const preview=await call(path,{})
  Object.assign(cards.K2Person.at(-1),{noTag:false,_beginDate:'edited'})
  await call(path,{action:'apply',confirm:true,token:preview.token},409)
  await button('Задания').click()
  await page.locator('.records-grid tr').filter({hasText:retry.id}).getByRole('button',{name:'Открыть'}).click()
  await button('Сверить результат').click()
  await button('Перестроить план').click()
  await button('Применить новый план').click()
  await until(()=>retry.state()==='Completed')
  assert(cards.K2Person.at(-1).IsInactive)
  console.log('OK: keeper drift stops archival, new relation ID accepted, replan ticket and UI')
}
