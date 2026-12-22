import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {once} from 'node:events';
import {setTimeout as delay} from 'node:timers/promises';

const dotnet=process.env.DOTNET||'dotnet';
const hr='http://127.0.0.1:5121';
const worker=Object.fromEntries(Object.entries(process.env).filter(([key])=>
  /^(CMDB__Worker(User|Password)$|Secrets__)/i.test(key)));

async function ready(mock){
  const deadline=Date.now()+15000;
  while(Date.now()<deadline && mock.exitCode===null && mock.signalCode===null){
    try{
      const res=await fetch(hr+'/test',{redirect:'error',signal:AbortSignal.timeout(1000)});
      if(res.ok && (await res.json()).scenarios?.includes('rehire'))return;
    }catch{ /* Mock is still starting. */ }
    await delay(150);
  }
  throw Error('Mock unavailable: '+hr);
}

for(const scenario of ['rehire','substitute','successor','dismiss']){
  const env={PATH:process.env.PATH,HOME:process.env.HOME,TMPDIR:process.env.TMPDIR,
    ASPNETCORE_ENVIRONMENT:'Development',MOCK_PREFIX:'QA'+randomUUID()+'-'};
  const mock=spawn(dotnet,['src/Mock/bin/Debug/net10.0/Mock.dll','--urls='+hr],{env,stdio:'inherit'});
  await once(mock,'spawn');
  const closed=once(mock,'exit');
  try{
    await ready(mock);
    // Live.Run creates and disposes its own SQLite store for this scenario.
    const test=spawn(dotnet,['tests/bin/Debug/net10.0/Checks.dll','--live'],{
      stdio:'inherit',env:{...env,...worker,QA_SCENARIO:scenario}});
    const [code,signal]=await once(test,'exit');
    if(code!==0)throw Error('Robot test failed: '+scenario+' ('+(signal??code)+')');
  }finally{
    if(mock.exitCode===null && mock.signalCode===null)mock.kill();
    await closed;
  }
}
