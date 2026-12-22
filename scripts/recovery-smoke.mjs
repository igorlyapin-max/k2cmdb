// Real K2 process, isolated SQLite and a CMDBuild REST fixture that loses a write acknowledgement.
import {spawn,spawnSync} from 'node:child_process'
import {createServer} from 'node:http'
import {once} from 'node:events'
import {mkdtempSync,rmSync} from 'node:fs'
import {tmpdir} from 'node:os'
import {join,resolve} from 'node:path'
import {setTimeout as sleep} from 'node:timers/promises'
import assert from 'node:assert/strict'

const root=mkdtempSync(join(tmpdir(),'k2-recovery-'))
const url='http://127.0.0.1:5173'
const person='K2TestPerson', business='K2TestBusinessObject'
const owners=new Map(Array.from({length:101},(_,i)=>[101+i,1]))
const writes=[]
let proc
let stoppedBeforeWrite=false
function link(id){
  return {_id:id+1000,_type:'K2TestOwner',_sourceId:id,_sourceType:business,_destinationId:owners.get(id),
    _destinationType:person,_direction:'direct',_beginDate:'link-'+owners.get(id),_can_update:true}
}
const cmdb=createServer(async(req,res)=>{
  const path=req.url.split('?')[0].split('/v3/')[1]
  const send=data=>res.writeHead(200,{'Content-Type':'application/json'}).end(JSON.stringify({success:true,data}))
  if(path==='sessions/current')return send({username:req.headers.authorization?'worker':'operator',rolePrivileges:{admin_classes_modify:true}})
  if(path==='domains/K2TestOwner')return send({active:true,sourceEditable:true,cardinality:'N:1'})
  if(path==='classes/'+business+'/attributes')return send([{name:'Owner',type:'reference',direction:'direct',
    domain:'K2TestOwner',active:true,writable:true,_can_update:true}])
  const [,cls,,key,sub]=path.split('/')
  const id=Number(key)
  if(cls===person){
    if(!sub)return send({_id:id,_type:cls,_beginDate:'v1',IsInactive:false,HrRobotExcluded:false})
    return send([...owners].filter(([,owner])=>owner===id).map(([r])=>({...link(r),_direction:'inverse',_sourceId:id,
      _sourceType:person,_destinationId:r,_destinationType:business})))
  }
  if(cls!==business||!owners.has(id))return res.writeHead(404).end()
  if(sub)return send([link(id)])
  if(req.method==='PUT'){
    if(!stoppedBeforeWrite){
      stoppedBeforeWrite=true
      proc.kill('SIGKILL')
      return
    }
    if(id===201)owners.set(id,3)
    if(req.headers['if-match']!=='"v'+owners.get(id)+'"')return res.writeHead(412).end()
    let body=''
    for await(const chunk of req)body+=chunk
    assert(req.headers.authorization?.startsWith('Basic '))
    assert.deepEqual(JSON.parse(body),{Owner:2})
    owners.set(id,2)
    writes.push(id)
    if(writes.length===41){
      proc.kill('SIGKILL')
      return
    }
  }
  res.setHeader('ETag','"v'+owners.get(id)+'"')
  send({_id:id,_type:cls,_beginDate:'v'+owners.get(id),HrRobotExcluded:false,Owner:owners.get(id)})
})
cmdb.listen(0,'127.0.0.1')
await once(cmdb,'listening')
const settings={cwd:resolve('src/K2'),env:{PATH:process.env.PATH,HOME:process.env.HOME,ASPNETCORE_ENVIRONMENT:'Development',
  ASPNETCORE_URLS:url,PublicOrigin:url,Storage__Path:join(root,'store.db'),Auth__StateDir:join(root,'auth'),
  CMDB__Url:'http://127.0.0.1:'+cmdb.address().port,CMDB__WorkerUser:'worker',CMDB__WorkerPassword:'fixture',
  Worker__ResponsibilityDomains:'K2TestOwner',CMDB__VerifiedIfMatch:'true'}}
const dotnet=process.env.DOTNET||'dotnet',dll='bin/Debug/net10.0/K2.dll'
async function until(fn){
  for(let i=0;i<400;i++){
    const result=await fn()
    if(result)return result
    await sleep(100)
  }
  throw Error('timed out; writes='+writes.length)
}
async function start(expectCrash=false){
  proc=spawn(dotnet,[dll],{...settings,stdio:['ignore','ignore','inherit']})
  await until(async()=>{
    if(expectCrash&&proc.signalCode==='SIGKILL')return true
    if(proc.exitCode!==null||proc.signalCode)throw Error('service failed')
    return fetch(url+'/metrics').then(r=>r.ok,()=>false)
  })
}
async function api(path,body){
  const r=await fetch(url+'/api/v1/'+path,{method:body?'POST':'GET',body:body&&JSON.stringify(body),
    headers:{'X-K2':'1',Origin:url,Cookie:'CMDBuild-Authorization=operator','Content-Type':'application/json'}})
  if(!r.ok)throw Error(path+' '+r.status+' '+await r.text())
  if(path==='resources/apply')assert.equal(r.status,202)
  return r.json()
}
try{
  const init=spawnSync(dotnet,[dll,'--init-db','--test-schema'],settings)
  assert.equal(init.status,0,init.stderr.toString())
  await start()
  const {token}=await api('resources/preview',{from:1,to:2,selected:[...owners.keys()].slice(0,100).map(i=>i+1000)})
  assert(token)
  const job=await api('resources/apply',{token})
  await until(()=>proc.signalCode==='SIGKILL')
  assert.equal(writes.length,0)
  await start(true)
  await until(()=>proc.signalCode==='SIGKILL')
  assert.equal(writes.length,41)
  await start()
  const state=await until(async()=>{
    const status=await api('jobs/'+job.id)
    if(status.state==='RequiresReview')throw Error(JSON.stringify(status))
    return status.state==='Completed'&&status
  })
  assert.equal(state.completed,100)
  assert.equal(new Set(writes).size,100)
  assert.equal(writes.length,100)
  assert.equal(owners.get(201),1)
  assert.deepEqual(await api('resources/apply',{token}),job)
  console.log('SIGKILL before write 1 and after write 41: recovered 100/100, no duplicate, no extra resource, idempotent confirmation')
  const second=await api('resources/preview',{from:1,to:2,selected:[1201]})
  const conflict=await api('resources/apply',{token:second.token})
  await until(async()=> (await api('jobs/'+conflict.id)).state==='RequiresReview')
  assert.equal(owners.get(201),3)
  assert.equal(writes.length,100)
  console.log('Concurrent third-party reassignment preserved and sent for review')
}finally{
  if(proc&&proc.exitCode===null&&!proc.signalCode){
    proc.kill()
    await once(proc,'exit')
  }
  cmdb.closeAllConnections()
  cmdb.close()
  rmSync(root,{recursive:true,force:true})
}
