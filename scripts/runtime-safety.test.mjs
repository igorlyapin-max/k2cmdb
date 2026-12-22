import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { test } from 'node:test';
import { prepareHistory } from './reset-test.mjs';

const data = {classes:{K2TestPerson:{cards:[{_id:17}]}}, domains:{}};
function lab() {
  return ['cmdbuild_app','cmdbuild_db'].map((name,i) => ({
    Name:'/' + name, Id:String(i).repeat(64), State:{Running:true},
    Config:{
      Labels:{'com.docker.compose.service':name,'com.docker.compose.project':'lab'},
      Env:['POSTGRES_HOST=cmdbuild_db','POSTGRES_PORT=5432','POSTGRES_DB=cmdbuild_4']
    },
    NetworkSettings:{
      Ports:{'8080/tcp':[{HostIp:'127.0.0.1',HostPort:'8090'}]},
      Networks:{lab:{NetworkID:'lab', IPAddress:'172.20.0.' + (i+2)}}
    }
  }));
}

test('no history approval, remote Docker endpoint or non-default context: no DB access', () => {
  const reject = () => assert.fail('unexpected Docker access');
  for (const env of [{DOCKER_HOST:'tcp://other.invalid:2375'},{DOCKER_CONTEXT:'other'}])
    assert.throws(() => prepareHistory(data,null,true,reject,env), /Docker context/);
  assert.throws(() => prepareHistory(data,null,true,() => 'other',{}), /Docker context/);
  assert.throws(() => prepareHistory(data,null,false,() => 'default',{}), /--purge-test-history/);
});

test('wrong REST port, unrelated database or container replacement stops preparation', () => {
  for (const change of [
    ([app]) => {app.NetworkSettings.Ports['8080/tcp'][0].HostPort = '9080';},
    ([,db]) => {db.NetworkSettings.Networks.lab.NetworkID = 'other';},
    ([app], call) => {if (call > 1) app.Id = 'a'.repeat(64);}
  ]) {
    let inspections = 0;
    const docker = ([command]) => {
      if (command === 'context') return 'default';
      assert.equal(command,'inspect');
      const containers = lab();
      change(containers,++inspections);
      return JSON.stringify(containers);
    };
    assert.throws(() => prepareHistory(data,null,true,docker,{}), /соответствие|Изменились контейнеры/);
  }
});

test('archive failure aborts preflight after read-only comparison on the pinned DB', () => {
  const calls = [];
  const docker = (argv, input) => {
    if (argv[0] === 'context') return 'default';
    if (argv[0] === 'inspect') return JSON.stringify(lab());
    assert.deepEqual(argv.slice(0,5),['exec','-i','1'.repeat(64),'sh','-c']);
    calls.push(argv[5].split(' ')[1]);
    if (argv[5].startsWith('exec pg_dump ')) throw Error('dump failed');
    assert.match(input,/BEGIN READ ONLY/);
    assert.match(input,/ARRAY\[17\]/);
    assert.doesNotMatch(input,/TRUNCATE TABLE/);
  };
  assert.throws(() => prepareHistory(data,null,true,docker,{}), /dump failed/);
  assert.deepEqual(calls,['psql','pg_dump']);
});

// Render only. No Docker daemon, project .env or service env_file contents are needed.
function config(files,extra = {}) {
  const cli = process.env.K2_COMPOSE_CLI;
  return JSON.parse(execFileSync(cli || 'docker',[
    ...(cli ? [] : ['compose']), '--env-file','/dev/null',...files.flatMap(f => ['-f',f]),
    'config','--no-env-resolution','--format','json'
  ], {cwd:new URL('../',import.meta.url), stdio:'pipe', env:{
    PATH:process.env.PATH, HOME:process.env.HOME, DOCKER_HOST:'unix:///nonexistent/k2-no-daemon.sock',
    CMDB_URL:'https://prod.invalid/cmdbuild', PUBLIC_ORIGIN:'https://prod.invalid', HR_URL:'https://hr.invalid',
    HR_COMPANIES:'42', WORKER_ENABLED:'true', WORKER_USER:'production', WORKER_PASSWORD:'production',
    SYSLOG_ADDRESS:'udp://logs.invalid:514', ...extra
  }}));
}

test('test Compose separates services, volumes, network, ports, worker and logging', () => {
  const prod = config(['compose.yaml','compose.syslog.yaml']);
  assert.deepEqual(Object.keys(prod.services),['k2']);
  assert.equal(prod.services.k2.environment.Logging__CollectorEnabled,'true');
  assert.throws(() => config(['compose.test.yaml']), /K2_TEST_CMDB_URL/);
  const testEnv = {K2_TEST_CMDB_URL:'https://test.invalid/cmdbuild',K2_TEST_PUBLIC_ORIGIN:'https://test.invalid'};
  const isolated = config(['compose.test.yaml'],testEnv);
  assert.notEqual(prod.name,isolated.name);
  assert.doesNotMatch(JSON.stringify(isolated),/prod\.invalid|production|\.auth\.env|hr\.invalid/);
  for (const key of ['networks','volumes']) {
    const names = Object.values(prod[key]).map(x => x.name);
    for (const item of Object.values(isolated[key])) assert(!names.includes(item.name));
  }
  const k2 = isolated.services['k2-test'];
  assert.deepEqual(k2.volumes.map(v => v.source).sort(),['test-auth-state','test-processing-data']);
  assert.equal(k2.environment.CMDB__Url,testEnv.K2_TEST_CMDB_URL);
  assert.equal(k2.environment.HR__Url,'http://mock:8080');
  assert.equal(k2.environment.Worker__Enabled,'false');
  assert.equal(k2.environment.DebugLogging__Enabled,'false');
  assert.equal(k2.ports[0].published,'5110');
  assert.equal(isolated.services.mock.ports[0].published,'5111');
  const verbose = config(['compose.test.yaml','compose.test.syslog.yaml'],{
    ...testEnv,K2_TEST_DEBUG_ENABLED:'true',K2_TEST_DEBUG_LEVEL:'Verbose',K2_TEST_SYSLOG_ADDRESS:'udp://test.invalid:514'
  });
  for (const service of Object.values(verbose.services)) {
    assert.equal(service.environment.DebugLogging__Enabled,'true');
    assert.equal(service.environment.DebugLogging__Level,'Verbose');
    assert.equal(service.logging.options['syslog-address'],'udp://test.invalid:514');
  }
});
