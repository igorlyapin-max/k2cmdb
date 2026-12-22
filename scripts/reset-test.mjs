import { lstatSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { isIPv4 } from 'node:net';
import { execFileSync } from 'node:child_process';
import { connect } from './bootstrap.mjs';

// Fixed inventory of the old test installation. Never infer deletion rights from a prefix,
// a live mapping profile, or the schema of a later release.
const technical = {
  K2PersonIdentity:'Кадровые идентификаторы физлиц',
  K2IdentityConfig:'Кадры: Источники идентификации',
  K2SchemaConfig:'Кадры: Конфигурация схемы',
  K2SchemaDeployment:'Кадры: Развёртывание схемы',
  K2MappingProfile:'Кадры: Профиль маппинга',
  K2MappingRule:'Кадры: Правило атрибутов',
  K2RelationRule:'Кадры: Правило связи',
  K2ProfileVersion:'Кадры: Версия профиля',
  K2Conflict:'Кадры: Конфликт',
  K2SyncRun:'Кадры: Запуск сверки',
  K2IdentityMerge:'Кадры: Журнал объединений физлиц',
  K2Observation:'Кадры: Контроль назначений',
  HrOffboardingCase:'Кадры: Кейс увольнения',
  HrSubstitutionCase:'Кадры: Кейс замещения',
  HrRelationTransferLog:'Кадры: Журнал переноса связей',
  HrObjectInvalidationLog:'Кадры: Журнал деактуализации объектов',
  HrSyncSettings:'Кадры: Настройки синхронизации'
};
const types = {
  LegalEntity:'Юридическое лицо',
  ManagerialUnit:'Управленческое подразделение',
  AdministrativeUnit:'Административное подразделение',
  RegularPosition:'Регулярная должность',
  Position:'Штатная единица',
  Person:'Физическое лицо',
  Employee:'Сотрудник',
  Employment:'Назначение',
  BusinessObject:'Бизнес-объект'
};
const classNames = new Map(Object.entries(technical));
for (const [type, label] of Object.entries(types)) classNames.set('K2Test' + type, 'Тест Кадры: ' + label);
const domainNames = new Map();
for (const [type, targets] of Object.entries({
  ManagerialUnit:['ManagerialUnit'],
  AdministrativeUnit:['AdministrativeUnit','LegalEntity'],
  Position:['LegalEntity','AdministrativeUnit','ManagerialUnit','RegularPosition'],
  Employee:['Person','LegalEntity'],
  Employment:['Employee','Position']
})) for (const target of targets) {
  domainNames.set('K2' + type + 'To' + target, {
    source:'K2Test' + type, destination:'K2Test' + target, labels:['Кадры: ' + types[target]]
  });
}
domainNames.set('K2Responsible', {source:'K2TestBusinessObject', destination:'K2TestPerson', labels:['Кадры: Ответственный']});
domainNames.set('K2TestOwner', {source:'K2TestBusinessObject', destination:'K2TestPerson',
  labels:['Кадры: Владелец'], field:'Owner', caption:'Владелец'});
domainNames.set('K2IdentityPerson', {source:'K2PersonIdentity', destination:'K2TestPerson',
  labels:['Кадры: Физическое лицо','Кадры: Идентификация'], field:'PersonCard', caption:'Физическое лицо'});
const widgetNames = new Map([['K2Import','Кадровая выгрузка'], ['K2ResourceTransfer','Перепривязать ресурсы']]);

const url = 'http://127.0.0.1:8090/cmdbuild';
let get, list, write;

function idOf(row) {
  if (!/^[1-9]\d*$/.test(row._id) || !Number.isSafeInteger(Number(row._id)))
    throw Error('Некорректный идентификатор записи');
  return String(row._id);
}

function checkClass(cls, name) {
  if (!classNames.has(name) || cls.name !== name || cls.description !== classNames.get(name) ||
      cls.type !== 'standard' || cls.prototype || cls.parent && cls.parent !== 'Class')
    throw Error('Не подтверждена принадлежность класса: ' + name);
  for (const w of cls.widgets ?? []) {
    if (!widgetNames.has(w._type) || w._label !== widgetNames.get(w._type))
      throw Error('Посторонний виджет в классе ' + name);
  }
}

function checkDomain(d, name) {
  const spec = domainNames.get(name);
  if (!spec || d.name !== name || !spec.labels.includes(d.description) ||
      d.source !== spec.source || d.destination !== spec.destination || d.cardinality !== (spec.field ? 'N:1' : 'N:N'))
    throw Error('Не подтверждена принадлежность домена: ' + name);
}

function checkReference(name, a) {
  const spec = domainNames.get(a.domain);
  if (!spec?.field || spec.source !== name || spec.field !== a.name || a.description !== spec.caption ||
      a.type !== 'reference' || a.direction !== 'direct')
    throw Error('Посторонняя ссылка: ' + name + '.' + a.name);
}

async function inventory() {
  const classes = {}, domains = {};
  for (const entry of await list('classes')) {
    const name = entry.name;
    if (!name || classNames.has(entry.parent)) throw Error('Неизвестный класс или зависимый подкласс: ' + name);
    if (!classNames.has(name)) {
      if (/^K2Test/i.test(name) || entry.widgets?.some(w => widgetNames.has(w._type)))
        throw Error('Класс вне разрешённого списка: ' + name);
      continue;
    }
    if (classes[name]) throw Error('Повтор класса ' + name);
    const definition = await get('classes/' + name);
    checkClass(definition, name);
    // CMDBuild may swap IdTenant and IdClass after the class cache is refreshed.
    const attributes = await list('classes/' + name + '/attributes');
    attributes.sort((a,b) => a.name.localeCompare(b.name));
    classes[name] = {definition, attributes, cards:[]};
  }
  for (const entry of await list('domains')) {
    const name = entry.name;
    if (!name) throw Error('Не удалось определить имя домена');
    if (!domainNames.has(name)) {
      const d = entry.source && entry.destination ? entry : await get('domains/' + encodeURIComponent(name));
      if (!d.source || !d.destination || classNames.has(d.source) || classNames.has(d.destination))
        throw Error('Внешний домен или неизвестные концы связи: ' + name);
      continue;
    }
    if (domains[name]) throw Error('Повтор домена ' + name);
    const definition = await get('domains/' + name);
    checkDomain(definition, name);
    if (!classes[definition.source] || !classes[definition.destination])
      throw Error('Не найдены классы домена ' + name);
    const attributes = await list('domains/' + name + '/attributes');
    if (attributes.some(a => a.active && a._can_read === false))
      throw Error('Нельзя экспортировать атрибуты домена ' + name);
    domains[name] = {definition, attributes, relations:[]};
  }
  for (const [name, cls] of Object.entries(classes)) {
    for (const a of cls.attributes) {
      if (a.type === 'reference' || a.domain) {
        checkReference(name, a);
        if (!domains[a.domain]) throw Error('Не найден домен ' + a.domain);
      }
      if (a.active && a._can_read === false) throw Error('Нельзя экспортировать поле ' + name + '.' + a.name);
    }
  }
  return {classes, domains};
}

function checkSettings(classes) {
  for (const card of classes.K2SchemaConfig?.cards ?? []) {
    if (card.RecordKey !== 'active') continue;
    let config;
    try { config = JSON.parse(card.Payload); }
    catch { throw Error('Нельзя проверить активную конфигурацию K2SchemaConfig'); }
    for (const e of Object.values(config.entities)) {
      if (!classNames.has(e.className) || Object.values(e.links).some(d => !domainNames.has(d)))
        throw Error('Активная схема использует внешние объекты');
    }
    if (Object.keys(config.business ?? {}).some(name => name !== 'K2TestBusinessObject'))
      throw Error('Активная схема использует внешние бизнес-классы');
  }
}

async function snapshot() {
  const {classes, domains} = await inventory();
  const ids = new Map();
  for (const [name, cls] of Object.entries(classes)) {
    const path = 'classes/' + name + '/cards';
    const keys = new Set();
    ids.set(name, keys);
    for (const row of await list(path)) {
      const id = idOf(row);
      const card = await get(path + '/' + id);
      if (card._type !== name || idOf(card) !== id || keys.has(id) || card._can_delete === false ||
          !card._beginDate || row._beginDate && row._beginDate !== card._beginDate)
        throw Error('Нельзя подтвердить карточку в ' + name);
      keys.add(id);
      cls.cards.push(card);
    }
    cls.cards.sort((a,b) => a._id - b._id);
  }
  checkSettings(classes);
  // CMDBuild presents the same link relative to both cards. Export the canonical row once.
  const seen = new Set();
  for (const [name, keys] of ids) for (const id of keys) {
    for (const link of await list('classes/' + name + '/cards/' + id + '/relations')) {
      const domain = link._type;
      if (!Object.hasOwn(domains, domain) || String(link._sourceId) !== id ||
          !ids.get(link._destinationType)?.has(String(link._destinationId)))
        throw Error('Внешняя или неполная связь в классе ' + name);
      const path = 'domains/' + domain + '/relations/' + idOf(link);
      if (seen.has(path)) continue;
      const relation = await get(path);
      const {source, destination, cardinality} = domains[domain].definition;
      if (idOf(relation) !== idOf(link) || relation._type !== domain ||
          relation._sourceType !== source || relation._destinationType !== destination ||
          cardinality === 'N:N' && relation._can_delete === false ||
          !ids.get(source).has(String(relation._sourceId)) || !ids.get(destination).has(String(relation._destinationId)))
        throw Error('Не подтверждены участники связи ' + domain);
      domains[domain].relations.push(relation);
      seen.add(path);
    }
  }
  for (const d of Object.values(domains)) d.relations.sort((a,b) => a._id - b._id);
  return {classes, domains};
}

function backup(data) {
  const dist = fileURLToPath(new URL('../dist', import.meta.url));
  mkdirSync(dist, {recursive:true, mode:0o700});
  const parent = lstatSync(dist);
  if (!parent.isDirectory() || parent.uid !== process.getuid() || (parent.mode & 0o002))
    throw Error('Небезопасный каталог dist');
  const dir = mkdtempSync(join(dist, 'k2-reset-' + Date.now() + '-'));
  if (lstatSync(dir).mode & 0o077) throw Error('Небезопасные права каталога экспорта');
  const file = join(dir, 'snapshot.json');
  const bytes = Buffer.from(JSON.stringify({url, exportedAt:new Date().toISOString(), ...data}, null, 2));
  writeFileSync(file, bytes, {flag:'wx', mode:0o600, flush:true});
  if ((lstatSync(file).mode & 0o077) || !readFileSync(file).equals(bytes))
    throw Error('Не подтверждён экспорт: ' + file);
  console.log('Экспорт (включая настройки в cards технических классов):', file);
  return dir;
}

const socket = 'unix:///var/run/docker.sock';
function localDocker(args, input) {
  const argv = args[0] === 'context' ? args : ['--host',socket,...args];
  return execFileSync('docker', argv, {input, maxBuffer:128*1024*1024});
}

// Match the published REST port to the app and its database, then pin both container IDs.
function labTarget(docker) {
  const [app, db] = JSON.parse(docker(['inspect','--type','container','cmdbuild_app','cmdbuild_db']));
  const service = (c, name) => c?.Name === '/' + name && c.State?.Running &&
    /^[a-f0-9]{64}$/.test(c.Id) && c.Config.Labels?.['com.docker.compose.service'] === name;
  const project = app?.Config?.Labels?.['com.docker.compose.project'];
  const networks = Object.values(app?.NetworkSettings?.Networks ?? {});
  if (!service(app,'cmdbuild_app') || !service(db,'cmdbuild_db') || !project ||
      db.Config.Labels['com.docker.compose.project'] !== project ||
      !app.NetworkSettings.Ports?.['8080/tcp']?.some(p => p.HostPort === '8090' && ['127.0.0.1','0.0.0.0'].includes(p.HostIp)) ||
      !['POSTGRES_HOST=cmdbuild_db','POSTGRES_PORT=5432','POSTGRES_DB=cmdbuild_4'].every(v => app.Config.Env.includes(v)) ||
      networks.length !== 1 || !isIPv4(networks[0].IPAddress) || !networks[0].NetworkID ||
      !Object.values(db.NetworkSettings.Networks).some(n => n.NetworkID === networks[0].NetworkID))
    throw Error('Не подтверждено соответствие локального CMDBuild :8090 и тестовой БД');
  return {app:app.Id, db:db.Id, ip:networks[0].IPAddress};
}

// CMDBuild 4.2.0 refuses schema removal even for logically deleted rows.
// Do all fallible discovery and backup work before the first REST mutation.
export function prepareHistory(data, dir, purge, docker = localDocker, env = process.env) {
  if (env.DOCKER_HOST && env.DOCKER_HOST !== socket || env.DOCKER_CONTEXT && env.DOCKER_CONTEXT !== 'default' ||
      docker(['context','show']).toString().trim() !== 'default')
    throw Error('Сброс разрешён только в локальном Docker context default');
  const rows = new Map();
  for (const [name, cls] of Object.entries(data.classes)) {
    if (!classNames.has(name)) throw Error('Неизвестный класс');
    rows.set(name, cls.cards);
  }
  for (const [name, d] of Object.entries(data.domains)) {
    if (!domainNames.has(name)) throw Error('Неизвестный домен');
    rows.set('Map_' + name, d.relations);
  }
  const names = [...rows.keys()];
  if (!purge && [...rows.values()].some(items => items.length))
    throw Error('Сброс данных CMDBuild 4.2.0 требует отдельного разрешения --purge-test-history');
  const target = labTarget(docker);
  const exec = (command, argv, input) => docker(['exec','-i',target.db,'sh','-c',command,'sh',...argv],input);
  const tables = names.flatMap(name => [name, name + '_history']);
  const quoted = tables.map(t => 'public."' + t + '"');
  const db = '-h /var/run/postgresql -p 5432 -U "$POSTGRES_USER" -d cmdbuild_4';
  const sql = input => exec('exec psql -X ' + db + ' -v ON_ERROR_STOP=1',[],input);
  const connection = `IF NOT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database()
      AND client_addr = '${target.ip}'::inet) THEN RAISE EXCEPTION 'Нет подключения CMDBuild к тестовой БД'; END IF;`;
  const compare = quoted.map((t,i) => {
    const ids = (rows.get(tables[i]) ?? []).map(idOf).sort((a,b) => a-b);
    return `IF (SELECT ARRAY(SELECT "Id"::bigint FROM ONLY ${t} WHERE "Status"='A' ORDER BY "Id")) <>
      ARRAY[${ids.join(',')}]::bigint[] OR EXISTS (SELECT FROM ONLY ${t}
      WHERE "Status" IS NULL OR "Status" NOT IN (${purge ? "'A','N','U'" : "'A'"}))
      ${purge ? "OR NOT has_table_privilege('" + t + "','TRUNCATE')" : ''}
      THEN RAISE EXCEPTION 'Состав БД, история или права не соответствуют плану сброса'; END IF;`;
  }).join('\n');
  function verify() {
    if (!isDeepStrictEqual(target,labTarget(docker))) throw Error('Изменились контейнеры стенда');
    sql(`BEGIN READ ONLY; DO $$ BEGIN ${connection} ${compare} END $$; COMMIT;`);
  }
  verify();
  if (!purge) return {verify};
  const archive = exec('exec pg_dump ' + db + ' -Fc --strict-names "$@"',
    quoted.flatMap(t => ['-t',t]));
  const file = join(dir,'history.dump');
  writeFileSync(file,archive,{flag:'wx',mode:0o600,flush:true});
  const saved = readFileSync(file);
  const list = exec('exec pg_restore -l',[],saved).toString();
  if (!saved.equals(archive) || tables.some(t => !list.includes('TABLE DATA public ' + t + ' ')))
    throw Error('Неполный архив истории');
  console.log('Архив таблиц стенда:',file);
  const only = quoted.map(t => 'ONLY ' + t).join(', ');
  const checks = quoted.map(t => `
    IF EXISTS (SELECT FROM ONLY ${t} WHERE "Status" IS NULL OR "Status" NOT IN ('N','U'))
      THEN RAISE EXCEPTION 'В таблице есть активные или неизвестные записи'; END IF;`).join('\n');
  function clear() {
    if (!isDeepStrictEqual(target,labTarget(docker))) throw Error('Изменились контейнеры стенда');
    sql(`
    BEGIN;
    SET LOCAL lock_timeout = '5s';
    LOCK TABLE ${only} IN ACCESS EXCLUSIVE MODE;
    DO $$ BEGIN ${connection} ${checks} END $$;
    TRUNCATE TABLE ${only} RESTRICT;
    COMMIT;`);
  }
  return {verify,clear};
}

async function removeData({classes, domains}) {
  for (const [name, {definition}] of Object.entries(classes)) {
    if (!definition.widgets?.length) continue;
    const path = 'classes/' + name;
    const current = await get(path);
    checkClass(current, name);
    if (!isDeepStrictEqual(current.widgets, definition.widgets)) throw Error('Изменились виджеты ' + name);
    await write(path, 'PUT', {...current, widgets:[]});
    if ((await get(path)).widgets?.length) throw Error('Не сняты виджеты ' + name);
  }
  for (const [name, {definition, relations}] of Object.entries(domains)) {
    if (definition.cardinality !== 'N:N') continue;
    for (const relation of relations) {
      const path = 'domains/' + name + '/relations/' + idOf(relation);
      if (!isDeepStrictEqual(await get(path), relation)) throw Error('Изменилась связь ' + name);
      await write(path, 'DELETE');
    }
  }
  // N:1 links are reference fields. Delete their owning cards before the destinations.
  const owners = new Set(['K2TestBusinessObject','K2PersonIdentity']);
  const order = Object.keys(classes).sort((a,b) => Number(owners.has(b)) - Number(owners.has(a)));
  for (const name of order) {
    const path = 'classes/' + name + '/cards';
    for (const card of classes[name].cards) {
      const uri = path + '/' + idOf(card);
      const current = await get(uri);
      if (current._type !== name || idOf(current) !== idOf(card) || current._beginDate !== card._beginDate)
        throw Error('Изменилась карточка в ' + name);
      for (const link of await list(uri + '/relations')) {
        const spec = domainNames.get(link._type);
        if (!spec?.field || spec.source !== name || !domains[link._type]?.relations.some(r =>
          idOf(r) === idOf(link) && String(r._sourceId) === idOf(card) && String(r._destinationId) === String(link._destinationId)))
          throw Error('Новая или не удалённая связь в ' + name);
      }
      await write(uri, 'DELETE');
    }
    if ((await list(path)).length) throw Error('Остались карточки в ' + name);
  }
}

async function removeSchema(data) {
  const {classes, domains} = await inventory();
  for (const [name, cls] of Object.entries(classes)) {
    if (!data.classes[name] || cls.definition.widgets?.length ||
        !isDeepStrictEqual(cls.attributes, data.classes[name].attributes))
      throw Error('Изменилась схема класса ' + name);
  }
  for (const [name, domain] of Object.entries(domains)) {
    if (!isDeepStrictEqual(domain.definition, data.domains[name]?.definition))
      throw Error('Изменился домен ' + name);
  }
  for (const [name, cls] of Object.entries(classes)) {
    for (const a of cls.attributes.filter(a => a.type === 'reference')) {
      checkReference(name, a);
      await write('classes/' + name + '/attributes/' + a.name, 'DELETE');
    }
  }
  for (const name of Object.keys(domains)) {
    checkDomain(await get('domains/' + name), name);
    await write('domains/' + name, 'DELETE');
  }
  for (const name of Object.keys(classes)) {
    const path = 'classes/' + name;
    const cls = await get(path);
    checkClass(cls, name);
    if (cls.widgets?.length || (await list(path + '/cards')).length)
      throw Error('Класс больше не пуст: ' + name);
    await write(path, 'DELETE');
  }
  const remaining = await inventory();
  if (Object.keys(remaining.classes).length || Object.keys(remaining.domains).length)
    throw Error('Не подтверждено удаление тестовой схемы');
}

async function main() {
  const args = new Set(process.argv.slice(2));
  const apply = args.has('--apply'), purge = args.has('--purge-test-history');
  if ([...args].some(x => !['--dry-run','--apply','--confirm-reset-test','--purge-test-history'].includes(x)) ||
      apply !== args.has('--confirm-reset-test') || apply && args.has('--dry-run') || purge && !apply)
    throw Error('reset-test.mjs [--dry-run | --apply --confirm-reset-test [--purge-test-history]]');
  if (!/^http:\/\/(127\.0\.0\.1|localhost):8090\/cmdbuild\/?$/.test(process.env.CMDBUILD_BASE_URL ?? ''))
    throw Error('Разрешён только локальный тестовый CMDBUILD_BASE_URL=' + url);
  ({get, list, write} = await connect(url, {apply}));
  const data = await snapshot();
  console.log(apply ? 'Сброс' : 'Dry-run', url);
  for (const [name, cls] of Object.entries(data.classes))
    console.log('Класс', name, 'карточек:', cls.cards.length, 'виджетов:', cls.definition.widgets?.length ?? 0);
  for (const [name, d] of Object.entries(data.domains))
    console.log('Домен', name, 'связей:', d.relations.length);
  if (!Object.keys(data.classes).length && !Object.keys(data.domains).length) {
    console.log('Объектов для удаления нет');
  } else if (apply) {
    const history = prepareHistory(data, backup(data), purge);
    if (!isDeepStrictEqual(data, await snapshot())) throw Error('Стенд изменился после экспорта. Удаление отменено');
    history.verify();
    await removeData(data);
    history.clear?.();
    await removeSchema(data);
    console.log('Тестовая схема удалена. Глобальные компоненты сохранены.');
  }
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) await main();
