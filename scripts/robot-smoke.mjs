import {spawn} from 'node:child_process';
import {once} from 'node:events';
const dotnet=process.env.DOTNET||'dotnet';
for(const scenario of ['rehire','substitute','successor','dismiss']){
  const prefix='QA'+Date.now()+'-'
  const mock=spawn(dotnet,['src/Mock/bin/Debug/net10.0/Mock.dll','--urls=http://127.0.0.1:5121'],{
    env:{PATH:process.env.PATH,ASPNETCORE_ENVIRONMENT:'Development',MOCK_PREFIX:prefix},stdio:'inherit'})
  const closed=once(mock,'exit')
  try{
    await new Promise(resolve=>setTimeout(resolve,1200))
    if(mock.exitCode!==null)throw Error('Mock unavailable')
    const test=spawn(dotnet,['tests/bin/Debug/net10.0/Checks.dll','--live'],{stdio:'inherit',env:{...process.env,MOCK_PREFIX:prefix,QA_SCENARIO:scenario}})
    const [code]=await once(test,'exit')
    if(code)throw Error('Robot test failed')
  }finally{mock.kill();await closed}
}
