#!/usr/bin/env node

import { pathToFileURL } from 'node:url';
import schema from '../src/K2/schema.json' with {type:'json'};
export const model = {
  classes: [
    {
      name: 'HrLegalEntity',
      description: 'Кадры: Юридическое лицо',
      attributes: [
        stringAttr('HrLegalEntityId', 'Идентификатор юридического лица HR', 64),
        stringAttr('LegalName', 'Полное наименование', 512),
        stringAttr('ShortName', 'Краткое наименование', 255),
        stringAttr('LegalEntityStatus', 'Статус юридического лица', 64),
        stringAttr('Okpo', 'ОКПО', 64),
        stringAttr('Ogrn', 'ОГРН', 64),
        stringAttr('Inn', 'ИНН', 64),
        stringAttr('Kpp', 'КПП', 64),
        timestampAttr('LastSeenAt', 'Дата последнего появления в HR-выгрузке'),
        stringAttr('SourceVersion', 'Версия источника', 128),
      ],
    },
    {
      name: 'HrManagerialOrgUnit',
      description: 'Кадры: Подразделение управленческой структуры',
      attributes: [
        stringAttr('OrgUnitGID', 'Глобальный идентификатор подразделения', 128),
        stringAttr('ParentOrgUnitGID', 'Глобальный идентификатор родительского подразделения', 128),
        stringAttr('Kind', 'Тип подразделения', 128),
        stringAttr('OrgUnitName', 'Наименование подразделения', 512),
        textAttr('Path', 'Путь в управленческой иерархии'),
        integerAttr('Depth', 'Уровень в иерархии'),
        booleanAttr('SyncSubtreeEnabled', 'Включить синхронизацию нижестоящей иерархии'),
        booleanAttr('SyncExcluded', 'Исключить объект из синхронизации'),
        booleanAttr('EffectiveSync', 'Итоговый признак участия в синхронизации'),
        timestampAttr('LastSeenAt', 'Дата последнего появления в HR-выгрузке'),
        booleanAttr('MissingInLastSync', 'Отсутствует в последней HR-выгрузке'),
      ],
    },
    {
      name: 'HrPosition',
      description: 'Кадры: Штатная единица',
      attributes: [
        stringAttr('PositionGID', 'Глобальный идентификатор штатной единицы', 128),
        stringAttr('PositionName', 'Наименование должности', 512),
        stringAttr('RegularPositionGID', 'Глобальный идентификатор регулярной должности', 128),
        stringAttr('ParentGID', 'Глобальный идентификатор родительского объекта', 128),
        stringAttr('ManagerialOrgUnitName', 'Наименование подразделения в управленческой структуре', 512),
        stringAttr('AdministrativeOrgUnitGID', 'Глобальный идентификатор административного подразделения', 128),
        stringAttr('AdministrativeOrgUnitName', 'Наименование административного подразделения', 512),
        stringAttr('LegalEntity', 'Юридическое лицо', 64),
        booleanAttr('Withdrawn', 'Штатная единица выведена из административной структуры'),
        booleanAttr('EffectiveSync', 'Итоговый признак участия в синхронизации'),
        timestampAttr('LastSeenAt', 'Дата последнего появления в HR-выгрузке'),
        booleanAttr('MissingInLastSync', 'Отсутствует в последней HR-выгрузке'),
      ],
    },
    {
      name: 'HrPerson',
      description: 'Кадры: Физическое лицо',
      attributes: [
        stringAttr('PersonGID', 'Глобальный идентификатор физического лица', 128),
        stringAttr('Snils', 'СНИЛС', 64),
        stringAttr('FirstName', 'Имя', 255),
        stringAttr('LastName', 'Фамилия', 255),
        stringAttr('MiddleName', 'Отчество', 255),
        stringAttr('FullName', 'ФИО', 512),
        stringAttr('PrimaryEmailAddress', 'Основной email', 320),
        stringAttr('EmailResolutionStatus', 'Статус определения email', 128),
        timestampAttr('EmailLastResolvedAt', 'Дата последнего определения email'),
        timestampAttr('LastSeenAt', 'Дата последнего появления в HR-выгрузке'),
      ],
    },
    {
      name: 'HrEmployee',
      description: 'Кадры: Сотрудник',
      attributes: [
        stringAttr('EmployeeGID', 'Глобальный идентификатор сотрудника', 128),
        stringAttr('EmployeeID', 'Табельный номер', 128),
        stringAttr('PersonGID', 'Глобальный идентификатор физического лица', 128),
        stringAttr('LegalEntity', 'Юридическое лицо', 64),
        stringAttr('State', 'Состояние сотрудника', 128),
        stringAttr('AdEmployeeId', 'Табельный номер в MS AD employeeID', 128),
        stringAttr('EmailAddress', 'Email из MS AD emailaddress', 320),
        stringAttr('EmailSource', 'Источник email', 128),
        timestampAttr('EmailLastResolvedAt', 'Дата последнего определения email'),
        timestampAttr('LastSeenAt', 'Дата последнего появления в HR-выгрузке'),
      ],
    },
    {
      name: 'HrEmployment',
      description: 'Кадры: Назначение сотрудника',
      attributes: [
        stringAttr('EmploymentKey', 'Ключ назначения', 512),
        stringAttr('PositionGID', 'Глобальный идентификатор штатной единицы', 128),
        stringAttr('RegularPositionGID', 'Глобальный идентификатор регулярной должности', 128),
        stringAttr('EmployeeGID', 'Глобальный идентификатор сотрудника', 128),
        stringAttr('PersonGID', 'Глобальный идентификатор физического лица', 128),
        stringAttr('LegalEntity', 'Юридическое лицо', 64),
        dateAttr('HireDate', 'Дата приема'),
        dateAttr('DismissedDate', 'Дата отражения увольнения'),
        dateAttr('LastWorkingDate', 'Дата последнего рабочего дня'),
        booleanAttr('MainWorkPlace', 'Основное место работы'),
        doubleAttr('EmploymentPercentage', 'Доля ставки'),
        stringAttr('OperationMode', 'Режим работы', 128),
        stringAttr('State', 'Состояние сотрудника', 128),
        booleanAttr('IsActive', 'Назначение активно'),
        stringAttr('SourceProjection', 'Проекция источника', 128),
        timestampAttr('LastSeenAt', 'Дата последнего появления в HR-выгрузке'),
      ],
    },
    ...schema.technical.filter(c=>c.name.startsWith('Hr')),
  ],
};

const hrRobotExcludedAttribute = booleanAttr('HrRobotExcluded', 'Не управляется кадровым роботом');

let options, api;
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
options = parseArgs(process.argv.slice(2));

if (options.help) {
  printHelp();
  process.exit(0);
}

if (!options.baseUrl) {
  fail('Не задан CMDBuild base URL. Используйте --base-url или CMDBUILD_BASE_URL.');
}

if (!options.sessionId && (!options.username || !options.password)) {
  fail('Нужны --session-id или пара --username/--password.');
}

api = createApi(options);

await main();
}

async function main() {
  console.log(`CMDBuild: ${options.baseUrl}`);
  console.log(`Mode: ${options.dryRun ? 'dry-run' : options.deleteModel ? 'delete-model' : 'apply'}`);

  const existingClasses = await listClasses();
  if (options.deleteModel) {
    await deleteHrModel(existingClasses);
    if (options.deleteManagedAttribute) {
      for (const className of options.managedClasses) {
        await deleteAttributeIfExists(className, hrRobotExcludedAttribute.name);
      }
    }
    return;
  }

  for (const classDef of model.classes) {
    const classExists = await ensureClass(classDef, existingClasses);
    await ensureAttributes(classDef.name, classDef.attributes, { skipRead: options.dryRun && !classExists });
  }

  for (const className of options.managedClasses) {
    await ensureAttributes(className, [hrRobotExcludedAttribute]);
  }

  if (options.menuGroup) {
    await ensureMenuFolder(model.classes, options.menuGroup, options.menuFolder);
  }
}

async function listClasses() {
  const response = await api.request('GET', '/classes?detailed=true');
  return unwrapArray(response);
}

async function ensureClass(classDef, existingClasses) {
  const existing = existingClasses.find((item) => item.name === classDef.name || item._id === classDef.name);
  if (existing) {
    console.log(`class exists: ${classDef.name} (${classDef.description})`);
    return true;
  }

  const body = {
    name: classDef.name,
    description: classDef.description,
    type: 'standard',
    active: true,
    prototype: false,
  };

  const path = options.classScope ? `/classes?scope=${encodeURIComponent(options.classScope)}` : '/classes';
  await api.request('POST', path, body);
  console.log(`class created: ${classDef.name} (${classDef.description})`);
  return false;
}

async function deleteHrModel(existingClasses) {
  const classesByName = new Set(existingClasses.flatMap((item) => [item.name, item._id].filter(Boolean)));
  for (const classDef of [...model.classes].reverse()) {
    if (!classesByName.has(classDef.name)) {
      console.log(`class missing: ${classDef.name} (${classDef.description})`);
      continue;
    }

    await api.request('DELETE', `/classes/${encodeURIComponent(classDef.name)}`);
    console.log(`class deleted: ${classDef.name} (${classDef.description})`);
  }
}

async function ensureAttributes(className, attributes, config = {}) {
  const existingAttributes = config.skipRead ? [] : await listAttributes(className);
  for (const attr of attributes) {
    const existing = existingAttributes.find((item) => item.name === attr.name || item._id === attr.name);
    if (existing) {
      console.log(`attribute exists: ${className}.${attr.name} (${attr.description})`);
      continue;
    }

    await api.request('POST', `/classes/${encodeURIComponent(className)}/attributes`, attr);
    console.log(`attribute created: ${className}.${attr.name} (${attr.description})`);
  }
}

async function listAttributes(className) {
  const response = await api.request('GET', `/classes/${encodeURIComponent(className)}/attributes?limit=1000&detailed=true`);
  return unwrapArray(response);
}

async function deleteAttributeIfExists(className, attributeName) {
  const existingAttributes = await listAttributes(className);
  const existing = existingAttributes.find((item) => item.name === attributeName || item._id === attributeName);
  if (!existing) {
    console.log(`attribute missing: ${className}.${attributeName}`);
    return;
  }

  await api.request('DELETE', `/classes/${encodeURIComponent(className)}/attributes/${encodeURIComponent(attributeName)}`);
  console.log(`attribute deleted: ${className}.${attributeName}`);
}

async function ensureMenuFolder(classes, group, folderDescription) {
  try {
    const menus = unwrapArray(await api.request('GET', '/menu?detailed=true'));
    const existing = menus.find((item) => item.group === group || item._id === group || item.name === group);
    const folderId = 'hr-structure-sync';
    const folderNode = {
      _id: folderId,
      menuType: 'folder',
      objectDescription: folderDescription,
      children: classes.map((item) => ({
        _id: `hr-${item.name}`,
        menuType: 'class',
        objectTypeName: item.name,
        objectDescription: item.description,
        children: [],
      })),
    };

    if (existing) {
      const children = Array.isArray(existing.children) ? existing.children.filter((item) => item._id !== folderId) : [];
      const body = {
        ...existing,
        children: [...children, folderNode],
      };
      await api.request('PUT', `/menu/${encodeURIComponent(existing._id ?? existing.id ?? group)}`, body);
      console.log(`menu updated: ${group} / ${folderDescription}`);
      return;
    }

    const body = {
      group,
      type: 'default',
      device: 'default',
      children: [folderNode],
    };
    await api.request('POST', '/menu', body);
    console.log(`menu created: ${group} / ${folderDescription}`);
  } catch (error) {
    console.warn(`menu skipped: ${error.message}`);
  }
}

function createApi(config) {
  const baseUrl = config.baseUrl.replace(/\/+$/, '');
  return {
    async request(method, path, body) {
      const url = `${baseUrl}${path}`;
      const headers = {
        Accept: 'application/json',
        'CMDBuild-View': 'admin',
      };

      if (config.sessionId) {
        headers['CMDBuild-Authorization'] = config.sessionId;
      } else {
        headers.Authorization = `Basic ${Buffer.from(`${config.username}:${config.password}`).toString('base64')}`;
      }

      if (body !== undefined) {
        headers['Content-Type'] = 'application/json';
      }

      if (config.dryRun && method !== 'GET') {
        console.log(`dry-run ${method} ${path}`);
        console.log(JSON.stringify(body, null, 2));
        return { success: true, data: body };
      }

      const response = await fetch(url, {
        method,
        headers,
        body: body === undefined ? undefined : JSON.stringify(body),
      });

      const text = await response.text();
      const parsed = text ? parseJson(text, `${method} ${path}`) : {};
      if (!response.ok) {
        const message = parsed?.messages?.[0]?.message ?? parsed?.message ?? text;
        throw new Error(`${method} ${path} failed: HTTP ${response.status} ${message}`);
      }

      return parsed;
    },
  };
}

function parseArgs(argv) {
  const result = {
    baseUrl: process.env.CMDBUILD_BASE_URL,
    username: process.env.CMDBUILD_USERNAME,
    password: process.env.CMDBUILD_PASSWORD,
    sessionId: process.env.CMDBUILD_SESSION_ID,
    classScope: process.env.CMDBUILD_CLASS_SCOPE ?? '',
    dryRun: process.env.DRY_RUN === 'true',
    deleteModel: process.env.DELETE_MODEL === 'true',
    deleteManagedAttribute: process.env.DELETE_MANAGED_ATTRIBUTE === 'true',
    managedClasses: splitList(process.env.CMDBUILD_MANAGED_CLASSES),
    menuGroup: process.env.CMDBUILD_MENU_GROUP ?? '',
    menuFolder: process.env.CMDBUILD_MENU_FOLDER ?? 'Кадровая выгрузка',
    help: false,
  };

  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    const next = () => {
      index += 1;
      if (index >= argv.length) {
        fail(`У параметра ${arg} нет значения.`);
      }
      return argv[index];
    };

    if (arg === '--help' || arg === '-h') result.help = true;
    else if (arg === '--base-url') result.baseUrl = next();
    else if (arg === '--username') result.username = next();
    else if (arg === '--password') result.password = next();
    else if (arg === '--session-id') result.sessionId = next();
    else if (arg === '--class-scope') result.classScope = next();
    else if (arg === '--managed-class') result.managedClasses.push(next());
    else if (arg === '--managed-classes') result.managedClasses.push(...splitList(next()));
    else if (arg === '--menu-group') result.menuGroup = next();
    else if (arg === '--menu-folder') result.menuFolder = next();
    else if (arg === '--dry-run') result.dryRun = true;
    else if (arg === '--delete-model') result.deleteModel = true;
    else if (arg === '--delete-managed-attribute') result.deleteManagedAttribute = true;
    else fail(`Неизвестный параметр: ${arg}`);
  }

  result.managedClasses = [...new Set(result.managedClasses.filter(Boolean))];
  return result;
}

function stringAttr(name, description, maxLength = 255) {
  return {
    name,
    description,
    type: 'string',
    mode: 'write',
    active: true,
    maxLength,
  };
}

function textAttr(name, description) {
  return {
    name,
    description,
    type: 'text',
    mode: 'write',
    active: true,
  };
}

function integerAttr(name, description) {
  return {
    name,
    description,
    type: 'integer',
    mode: 'write',
    active: true,
  };
}

function doubleAttr(name, description) {
  return {
    name,
    description,
    type: 'double',
    mode: 'write',
    active: true,
  };
}

function booleanAttr(name, description) {
  return {
    name,
    description,
    type: 'boolean',
    mode: 'write',
    active: true,
  };
}

function dateAttr(name, description) {
  return {
    name,
    description,
    type: 'date',
    mode: 'write',
    active: true,
  };
}

function timestampAttr(name, description) {
  return {
    name,
    description,
    type: 'dateTime',
    mode: 'write',
    active: true,
  };
}

function unwrapArray(response) {
  if (Array.isArray(response)) return response;
  if (Array.isArray(response?.data)) return response.data;
  if (Array.isArray(response?.items)) return response.items;
  if (response?.data && typeof response.data === 'object') return [response.data];
  return [];
}

function parseJson(text, context) {
  try {
    return JSON.parse(text);
  } catch (error) {
    throw new Error(`${context} returned non-JSON response: ${text.slice(0, 200)}`);
  }
}

function splitList(value) {
  if (!value) return [];
  return value
    .split(',')
    .map((item) => item.trim())
    .filter(Boolean);
}

function fail(message) {
  console.error(message);
  process.exit(1);
}

function printHelp() {
  console.log(`
Создает HR-модель CMDBuild для кадрового робота.

Usage:
  node scripts/create-hr-cmdbuild-model.mjs --base-url URL --username USER --password PASS [options]
  node scripts/create-hr-cmdbuild-model.mjs --base-url URL --session-id SESSION [options]

Options:
  --base-url URL              Например http://host:8080/cmdbuild/services/rest/v3
  --username USER             Пользователь CMDBuild
  --password PASS             Пароль CMDBuild
  --session-id SESSION        Готовый CMDBuild session id
  --class-scope SCOPE         Опциональный query scope для POST /classes, например service
  --managed-classes A,B       Существующие бизнес-классы, куда добавить "Не управляется кадровым роботом"
  --managed-class A           То же, можно указать несколько раз
  --menu-group GROUP          Опционально создать/обновить меню для указанной группы
  --menu-folder NAME          Название папки меню, по умолчанию "Кадровая выгрузка"
  --dry-run                   Показать write-запросы без применения
  --delete-model              Удалить только HR-классы модели из этого скрипта
  --delete-managed-attribute  Вместе с --delete-model удалить HrRobotExcluded из --managed-classes
`);
}
