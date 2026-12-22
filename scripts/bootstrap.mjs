import { readFileSync, realpathSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';

// Shared transport only. Importing this module must not run bootstrap or load the current schema.
export async function connect(url, {apply, ui = false}) {
  const {CMDBUILD_USERNAME:user, CMDBUILD_PASSWORD:pass, CMDBUILD_SESSION_ID:session} = process.env;
  if (!url || !(session || user && pass))
    throw Error('Задайте CMDBUILD_BASE_URL и CMDBUILD_USERNAME/PASSWORD или CMDBUILD_SESSION_ID');
  if (!URL.canParse(url)) throw Error('Проверьте CMDBUILD_BASE_URL');
  const base = new URL(url);
  if (base.username || base.password || base.search || base.hash ||
      !(base.protocol === 'https:' || base.protocol === 'http:' && ['localhost','127.0.0.1'].includes(base.hostname)))
    throw Error('Требуется HTTPS или локальный адрес CMDBuild');
  base.pathname = base.pathname.replace(/\/$/, '') + '/services/rest/v3/';
  const auth = session ? {'CMDBuild-Authorization':session} :
    {Authorization:'Basic ' + Buffer.from(user + ':' + pass).toString('base64')};

  async function api(path, method = 'GET', body) {
    if (method !== 'GET' && !apply) throw Error('Запись в dry-run запрещена');
    const headers = {...auth};
    if (path !== 'sessions/current' && !/^(classes\/[^/]+\/cards|domains\/[^/]+\/relations)(?:[/?]|$)/.test(path))
      headers['CMDBuild-View'] = 'admin';
    if (body && !(body instanceof FormData)) {
      headers['Content-Type'] = 'application/json';
      body = JSON.stringify(body);
    }
    const res = await fetch(base.href + path, {method, headers, body, redirect:'error', signal:AbortSignal.timeout(60000)});
    const failure = method + ' ' + path + ': HTTP ' + res.status + ' ' + (res.headers.get('x-request-id') || '');
    if (!res.ok) throw Error(failure);
    if (res.status === 204 && method !== 'GET') return;
    const json = await res.json().catch(() => { throw Error('Некорректный JSON: ' + failure); });
    if (!json || json.success === false || method === 'GET' && json.data == null) throw Error(failure);
    return json;
  }
  const get = async path => (await api(path)).data;
  const list = async path => {
    const limit = 100000;
    const {data, meta} = await api(path + '?limit=' + limit + '&detailed=true');
    if (!Array.isArray(data) || (meta?.total != null ? Number(meta.total) !== data.length : data.length >= limit))
      throw Error('Неполная выборка: ' + path);
    return data;
  };
  const grants = (await get('sessions/current')).rolePrivileges;
  if (grants?.admin_classes_modify !== true || grants.admin_domains_modify !== true ||
      ui && grants.admin_uicomponents_modify !== true)
    throw Error('Недостаточно административных прав');
  return {get, list, write:api};
}

const components = [
  ['K2Import','Кадровая выгрузка','components/widget'],
  ['K2ResourceTransfer','Перепривязать ресурсы','components/widget'],
  ['K2Mapping','Настройка кадровой интеграции','custompages']
];

function testModel() {
  const schema = JSON.parse(readFileSync(new URL('../src/K2/schema.json', import.meta.url)));
  const catalog = JSON.parse(readFileSync(new URL('../src/K2/catalog.json', import.meta.url)));
  const binding = name => {
    const field = schema.bindings.find(a => a.name === name);
    if (!field) throw Error('Нет обязательного поля ' + name);
    return field;
  };
  const common = [...schema.flags, binding('HrRobotExcluded')];
  const attr = (name, description, type) => ({name, description, type, mode:'write', active:true,
    ...(type === 'string' ? {maxLength:512} : {})});
  const classes = [], domains = [];
  function domain(name, source, destination, label, cardinality = 'N:N') {
    domains.push({name, source, destination, description:'Кадры: ' + label, descriptionDirect:label,
      descriptionInverse:'Связанные объекты', cardinality, active:true, sourceEditable:true, targetEditable:true});
  }
  for (const [type, spec] of Object.entries(catalog)) {
    const name = 'K2Test' + type;
    classes.push({name, description:'Тест Кадры: ' + spec.label,
      fields:[...common, binding('HrExternalId'), ...Object.values(spec.fields).map(f => attr(f.target, f.label, f.type))],
      widgets:components.slice(0, type === 'Person' ? 2 : 1)});
    for (const target of Object.keys(spec.links))
      domain('K2' + type + 'To' + target, name, 'K2Test' + target, catalog[target].label);
  }
  const business = 'K2TestBusinessObject';
  classes.push({name:business, description:'Тест Кадры: Бизнес-объект', widgets:[],
    fields:[...common, {...attr('Owner','Владелец','reference'), domain:'K2TestOwner', direction:'direct'}]});
  domain('K2Responsible', business, 'K2TestPerson', 'Ответственный');
  domain('K2TestOwner', business, 'K2TestPerson', 'Владелец', 'N:1');
  return {classes, domains};
}

function upload(name, description) {
  const data = new FormData();
  data.append('data', new Blob([JSON.stringify({name, description, active:true, devices:['default']})], {type:'application/json'}));
  const bytes = execFileSync('zip', ['-q','-j','-',name + '.js'], {cwd:new URL('../ui/', import.meta.url)});
  data.append('file_0', new Blob([bytes], {type:'application/zip'}), name + '.zip');
  return data;
}

async function bootstrap() {
  const flags = new Set(process.argv.slice(2));
  const apply = flags.has('--apply'), ui = flags.has('--ui');
  if ([...flags].some(f => !['--ui','--replace-ui','--replace-widgets','--apply','--dry-run'].includes(f)) ||
      flags.has('--replace-ui') && flags.has('--replace-widgets') ||
      apply && flags.has('--dry-run') || !ui && (flags.has('--replace-ui') || flags.has('--replace-widgets')))
    throw Error('bootstrap.mjs [--ui [--replace-ui | --replace-widgets]] [--apply | --dry-run]');
  const model = testModel();
  const {get, list, write} = await connect(process.env.CMDBUILD_BASE_URL, {apply, ui});

  async function plan(replace) {
    const operations = [], references = [], widgets = [];
    const classes = await list('classes'), domains = await list('domains');
    for (const {name, description, fields, widgets:required} of model.classes) {
      const path = 'classes/' + name;
      const exists = classes.some(c => c.name.toLowerCase() === name.toLowerCase());
      const cls = exists ? await get(path) : null;
      if (!cls) operations.push(['POST','classes',{name, description, type:'standard', active:true, prototype:false}]);
      else if (cls.name !== name || cls.description !== description || cls.type !== 'standard' || cls.prototype || !cls.active)
        throw Error('Несовместимый класс ' + name);
      const attrs = exists ? await list(path + '/attributes') : [];
      if (attrs.some(a => /^Hr/.test(a.name) && !fields.some(f => f.name === a.name)))
        throw Error('Лишние служебные поля ' + name + ': требуется чистый стенд');
      for (const field of fields) {
        const old = attrs.find(a => a.name.toLowerCase() === field.name.toLowerCase());
        if (!old) {
          const queue = field.type === 'reference' ? references : operations;
          queue.push(['POST', path + '/attributes', field]);
        } else if (old.name !== field.name || old.type !== field.type || !old.active || !old.writable || old.immutable ||
                   old.mandatory && field.name.startsWith('Hr') ||
                   field.unique && !old.unique || field.maxLength && !(old.maxLength >= field.maxLength) ||
                   field.domain && (old.domain !== field.domain || old.direction !== field.direction))
          throw Error('Несовместимое поле ' + name + '.' + field.name);
      }
      if (!ui || !required.length) continue;
      const added = [];
      for (const [kind, label] of required) {
        const current = cls?.widgets?.filter(w => w._type === kind) ?? [];
        if (current.length) {
          if (current.length !== 1 || !current[0]._active) throw Error('Проверьте виджет ' + name + '.' + kind);
          continue;
        }
        const id = randomUUID();
        added.push({_id:id, _type:kind, _config:'WidgetId="' + id + '"', _label:label, _active:true,
          _required:false, _alwaysenabled:true, _hideincreation:kind === 'K2ResourceTransfer',
          _hideinedit:false, _inline:false});
      }
      if (added.length) widgets.push(['PUT', path, async () => {
        const current = await get(path);
        if (current.name !== name || current.description !== description ||
            current.widgets?.some(w => added.some(a => a._type === w._type)))
          throw Error('Изменился класс ' + name);
        return {...current, widgets:[...(current.widgets ?? []), ...added]};
      }]);
    }
    for (const d of model.domains) {
      if (!domains.some(x => x.name.toLowerCase() === d.name.toLowerCase())) operations.push(['POST','domains',d]);
      else {
        const old = await get('domains/' + d.name);
        if (['name','description','source','destination','cardinality','active','sourceEditable','targetEditable']
            .some(k => old[k] !== d[k])) throw Error('Несовместимый домен ' + d.name);
      }
    }
    operations.push(...references);
    if (ui) for (const [name, description, path] of components) {
      const matches = (await list(path)).filter(x => x.name.toLowerCase() === name.toLowerCase());
      const old = matches[0];
      if (matches.length > 1 || old && (old.name !== name || old.description !== description))
        throw Error('Не подтверждена принадлежность компонента ' + name);
      if (old && !(replace && (flags.has('--replace-ui') || flags.has('--replace-widgets') && path === 'components/widget'))) {
        if (!old.active) throw Error('Компонент отключён: ' + name);
        continue;
      }
      if (old && !/^[1-9]\d*$/.test(old._id)) throw Error('Некорректный ID компонента ' + name);
      operations.push([old ? 'PUT' : 'POST', old ? path + '/' + old._id : path, apply ? upload(name, description) : {name}]);
    }
    return [...operations, ...widgets];
  }

  const operations = await plan(true);
  for (const [method, path, data] of operations) {
    console.log(method, path, data.name || '');
    if (apply) await write(path, method, typeof data === 'function' ? await data() : data);
  }
  if (apply && operations.length && (await plan(false)).length) throw Error('Установка не подтверждена контрольным чтением');
  console.log(apply ? 'Применено' : 'План', operations.length);
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) await bootstrap();
