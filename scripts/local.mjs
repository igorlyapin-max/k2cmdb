import http from 'node:http';
import {spawn} from 'node:child_process';
import {createWriteStream, mkdirSync} from 'node:fs';
import {createInterface} from 'node:readline';
import {resolve} from 'node:path';

mkdirSync('dist',{recursive:true});
const logs=createWriteStream('dist/collector.ndjson',{flags:'a',mode:0o600});
const children=[];
const proxy=http.createServer((req,res)=>{
  if(req.headers.host!=='127.0.0.1:5102'){res.writeHead(400).end();return}
  const path=req.url;
  const prefix='/cmdbuild/k2cmdb/';
  if(!path.startsWith('/cmdbuild/')){res.writeHead(302,{Location:'/cmdbuild/ui/'}).end();return}
  const k2=path.startsWith(prefix);
  const upstream=http.request({host:'127.0.0.1',port:k2?5100:8090,path:k2?'/'+path.slice(prefix.length):path,method:req.method,
    headers:req.headers},response=>{
      res.writeHead(response.statusCode,response.headers);
      response.pipe(res);
    });
  upstream.on('error',()=>res.writeHead(502).end());
  req.pipe(upstream);
});
function stop(){
  proxy.close();
  for(const p of children)if(p.exitCode==null)p.kill('SIGTERM');
}
process.on('SIGTERM',stop);
process.on('SIGINT',stop);
proxy.on('error',e=>{console.error(e.code);stop()});
for(const name of ['Mock','K2']){
  const cwd=resolve('src',name);
  const env={PATH:process.env.PATH,HOME:process.env.HOME,ASPNETCORE_ENVIRONMENT:'Development',
    HR__Url:'http://127.0.0.1:5101',HR__ExpectedCompanies:'1,2,3',HR__CacheMinutes:'0',AD__ManagerGids:'E1,E2,E3,E4,E5,E6',Logging__CollectorEnabled:'true',
    Worker__ResponsibilityDomains:'K2Responsible,K2TestOwner'};
  for(const [k,v] of Object.entries(process.env))
    if(k.startsWith('DebugLogging__')||name==='K2'&&/^(CMDB|Worker|Access|Auth|Secrets|Storage)__/.test(k))env[k]=v;
  const child=spawn(process.env.DOTNET||'dotnet',['bin/Debug/net10.0/'+name+'.dll'],{cwd,env});
  children.push(child);
  child.on('exit',stop);
  for(const stream of ['stdout','stderr'])
    createInterface({input:child[stream]}).on('line',line=>{
      process[stream].write(line+'\n');
      try{logs.write(JSON.stringify({service:name,stream,record:JSON.parse(line)})+'\n')}
      catch{logs.write(JSON.stringify({service:name,stream,invalidRecord:true})+'\n')}
    });
}
proxy.listen(5102,'127.0.0.1');
