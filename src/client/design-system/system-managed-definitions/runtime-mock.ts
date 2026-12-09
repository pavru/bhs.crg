import { AxiosError, type AxiosResponse } from 'axios';
import { apiClient } from '@/shared/api/client';
import type { ClassificationGroup } from '@/shared/api/classificationTrees';
import type { EnumOptionDef } from '@/shared/api/enumTypes';
import type { SchemaField } from '@/shared/api/schema';
import type { DocumentType, PrimitiveTypeDef } from '@/shared/api/types';
import { access, mockApi } from '../story-api';
import { definitionActions, definitionIds, definitionMapping, fixtureTags, fixtureTime, newDefinitionFixtures } from './runtime-fixtures';

type RequestData = Record<string, unknown>;

function json<T>(value: unknown, fallback: T): T {
  if (value == null || value === '') return fallback;
  return (typeof value === 'string' ? JSON.parse(value) : value) as T;
}

function returnCopy<T>(value: T): T {
  return value == null ? value : structuredClone(value);
}

class FixtureRefusal extends Error {
  readonly status: number;
  constructor(status: number, message: string) {
    super(message);
    this.status = status;
  }
}

const forbid = (message: string): never => { throw new FixtureRefusal(403, message); };
const absent = (): never => { throw new FixtureRefusal(404, 'Запись в макете не найдена.'); };

function stable(value: unknown): string {
  return JSON.stringify(value, (_key, item) => item && typeof item === 'object' && !Array.isArray(item)
    ? Object.fromEntries(Object.entries(item).sort(([left], [right]) => left.localeCompare(right)))
    : item);
}

function protectedSchema(schema: DocumentType['schema']) {
  const { typstRenders: _presentation, ...definition } = schema;
  return {
    ...definition,
    fields: (schema.fields as SchemaField[] ?? []).map(({ title: _caption, ...field }) => field),
  };
}

const typeCollections = ['document-types', 'primitive-types', 'enum-types'] as const;
type TypeCollection = typeof typeCollections[number];

export function installDefinitionMock(writable: boolean): void {
  const { documentTypes, primitiveTypes, enumTypes, templates } = newDefinitionFixtures();
  for (const definition of documentTypes) definition.definitionActions = definitionActions(definition, writable);
  const groups = new Map<string, ClassificationGroup[]>([
    ['nomenclature', [{ id: 'classification-nomenclature', parentId: null, name: 'Электромонтаж', path: ['Электромонтаж'], version: '1' }]],
    ['supply-stage', [{ id: 'classification-supply', parentId: null, name: 'Первый этап', path: ['Первый этап'], version: '1' }]],
  ]);
  let nextId = 0;
  const id = () => 'mock-definition-' + ++nextId;

  function writeTreeValue(method: string, url: URL, body: RequestData, version?: string) {
    const tree = enumTypes.find(item => item.id === definitionIds.tree) ?? absent();
    const code = String(body.code ?? url.searchParams.get('code') ?? '');
    const label = String(body.label ?? '').trim();
    if (tree.protectedValueCodes?.includes(code)) forbid('Системное значение защищено.');
    if (!version) throw new FixtureRefusal(400, 'Не указана версия перечисления.');
    if (version !== tree.version) throw new FixtureRefusal(409, 'Дерево групп уже изменилось.');
    const existing = tree.values.find(value => value.code === code);
    if (method === 'post') {
      if (!code || !label || existing) throw new FixtureRefusal(400, 'Укажите уникальный код и название.');
      tree.values.push({ code, label });
    } else {
      if (!existing) return absent();
      if (method === 'delete') {
        if (groups.get(code)?.length) throw new FixtureRefusal(409, 'Дерево содержит группы.');
        tree.values = tree.values.filter(value => value.code !== code);
      } else {
        if (!label) throw new FixtureRefusal(400, 'Укажите название.');
        existing.label = label;
      }
    }
    tree.version = String(Number(tree.version) + 1);
    return tree;
  }

  function typeOperation(collection: TypeCollection, key: string, action: string, itemId: string, method: string, body: RequestData) {
    const items = collection === 'document-types' ? documentTypes : collection === 'primitive-types' ? primitiveTypes : enumTypes;
    if (!key && method === 'get') return items;
    const target = items.find(item => item.id === key);
    if (method === 'get') {
      if (action === 'usage') return { reasons: [], inUse: false };
      if (action === 'audit') return { typeId: key, typeName: target?.name ?? '', instanceCount: 0, findings: [] };
      if (action === 'binding-templates') return templates.filter(item => item.documentTypeId === key);
      return target ?? absent();
    }

    if (action === 'validate-typst-blocks') return [];
    if (action === 'identity-impact') return { changed: false, before: [], after: [], affectedLinks: 0 };
    if (action === 'audit') return { applied: 0, failed: 0, errors: [] };

    if (method === 'post' && !key) {
      const base = { name: String(body.name ?? ''), code: String(body.code ?? ''), id: id(), group: null, createdAt: fixtureTime, updatedAt: fixtureTime };
      if (collection === 'document-types') {
        const definition: DocumentType = {
          ...base, schema: json(body.schema, { fields: [] }), kind: body.kind === 'Document' ? 'Document' : 'Composite',
          module: String(body.module ?? 'core'), parentId: body.parentId as string | null ?? null, pluginBindings: {},
          group: body.group as string | null ?? null, isAbstract: Boolean(body.isAbstract), allowsProxy: false, visibility: 'Shared',
          readChannels: [], storage: 'SharedObject', editLevel: 'Open',
        };
        definition.definitionActions = definitionActions(definition, writable);
        documentTypes.push(definition);
        return definition;
      }
      if (collection === 'primitive-types') {
        const baseType = body.baseType === 'number' || body.baseType === 'date' ? body.baseType : 'string';
        const definition: PrimitiveTypeDef = { ...base, baseType, description: String(body.description ?? ''),
          constraints: json(body.constraints, {}), allowedTags: json<string[]>(body.allowedTags, []) };
        primitiveTypes.push(definition);
        return definition;
      }
      const definition = { ...base, description: String(body.description ?? ''), values: json<EnumOptionDef[]>(body.values, []) };
      enumTypes.push(definition);
      return definition;
    }

    if (!target) return absent();
    if (action === 'binding-templates') {
      const item = templates.find(entry => entry.id === itemId && entry.documentTypeId === key);
      if (method === 'post') {
        const template = { ...body, id: id(), documentTypeId: key, name: String(body.name ?? ''), targetFieldKey: body.targetFieldKey as string ?? null,
          columnMappings: json<Record<string, string>>(body.columnMappings, {}), sortOrder: templates.length, createdAt: fixtureTime, updatedAt: fixtureTime };
        templates.push(template);
        return template;
      }
      if (!item) return absent();
      if (method === 'delete') templates.splice(templates.indexOf(item), 1);
      else Object.assign(item, body);
      return item;
    }

    if (action === 'schema' && 'schema' in target) {
      const schema = json<Record<string, unknown>>(body.schema, { fields: [] });
      if (key === definitionIds.group && stable(protectedSchema(schema)) !== stable(protectedSchema(target.schema))) {
        forbid('В системном определении защищены состав и структура полей.');
      }
      target.schema = schema;
      return target;
    }
    if ([definitionIds.group, definitionIds.estimate, definitionIds.money, definitionIds.tree].includes(key)) {
      forbid('Системное определение защищено.');
    }
    if (method === 'delete') {
      const index = items.findIndex(item => item.id === key);
      items.splice(index, 1);
      return null;
    }
    if (action === 'group') target.group = body.group as string | null;
    else if ('schema' in target) {
      if (action === 'module') target.module = String(body.module);
      else if (action === 'abstract') target.isAbstract = Boolean(body.isAbstract);
      else if (action === 'allows-proxy') target.allowsProxy = Boolean(body.allowsProxy);
      else Object.assign(target, { name: body.name, code: body.code, parentId: body.parentId });
    } else if ('constraints' in target) {
      Object.assign(target, { name: body.name, description: body.description, constraints: json(body.constraints, target.constraints), allowedTags: body.allowedTags });
    } else {
      Object.assign(target, { name: body.name, description: body.description, values: json(body.values, target.values) });
    }
    return target;
  }

  function call(method: string, url: URL, body: RequestData, version?: string) {
    const pathname = url.pathname.replace(/^\/api\//, '/');
    const [collection, key = '', action = '', itemId = ''] = pathname.slice(1).split('/');
    const check = method === 'post' && ['identity-impact', 'validate-typst-blocks'].includes(action);
    if (method !== 'get' && !writable && !check) forbid('Доступен только просмотр.');
    if (collection === 'account' && key === 'access') {
      const permissions = [...new Set([...access.permissions.flat(), 'core.types.read', 'core.catalog.read'])];
      return { ...access, permissions: permissions.filter(permission => writable || !permission.endsWith('.edit')) };
    }
    if (collection === 'enum-types' && key === definitionIds.tree && action === 'values') return writeTreeValue(method, url, body, version);
    if (typeCollections.some(name => name === collection)) return typeOperation(collection as TypeCollection, key, action, itemId, method, body);
    if (collection === 'tags') return fixtureTags;
    if (collection === 'field-mapping') return definitionMapping(documentTypes);
    if (collection === 'classification-trees') {
      if (!key) return enumTypes.find(item => item.id === definitionIds.tree)?.values ?? [];
      const tree = url.searchParams.get('tree') ?? '';
      const saved = groups.get(tree) ?? [];
      if (method === 'get') return saved;
      if (itemId === 'archive' || action === 'archive') {
        groups.set(tree, saved.filter(item => item.id !== action));
        return null;
      }
      const parentId = body.parentId as string | null ?? null;
      const name = String(body.name ?? '');
      const parent = saved.find(item => item.id === parentId);
      const current = saved.find(item => item.id === action);
      const group = { id: current?.id ?? id(), parentId, name, path: [...(parent?.path ?? []), name], version: String(Number(current?.version ?? '0') + 1) };
      groups.set(tree, current ? saved.map(item => item.id === current.id ? group : item) : [...saved, group]);
      return group;
    }
    if (pathname === '/templates/code-usage') return { count: 0 };
    if (pathname === '/templates/systemlib') return { content: '' };
    return mockApi(pathname, method);
  }

  apiClient.defaults.adapter = async config => {
    const url = new URL(config.url ?? '/', location.origin);
    for (const [key, value] of Object.entries(config.params ?? {})) {
      if (value != null) url.searchParams.set(key, String(value));
    }
    const method = config.method ?? 'get';
    const data = json<RequestData>(config.data, {});
    try {
      return { config, status: 200, statusText: 'OK', headers: {}, data: returnCopy(call(method, url, data, config.headers.get('If-Match')?.toString())) };
    } catch (error) {
      if (!(error instanceof FixtureRefusal)) throw error;
      const response: AxiosResponse = { config, status: error.status, statusText: error.message, headers: {}, data: { error: error.message } };
      throw new AxiosError(error.message, AxiosError.ERR_BAD_REQUEST, config, undefined, response);
    }
  };

  const nativeFetch = window.fetch.bind(window);
  window.fetch = async (input, init) => {
    const url = new URL(typeof input === 'string' ? input : input instanceof URL ? input.href : input.url, location.href);
    if (url.origin !== location.origin || !url.pathname.startsWith('/api/')) return nativeFetch(input, init);
    const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toLowerCase();
    const body = typeof init?.body === 'string' ? init.body : input instanceof Request && method !== 'get' ? await input.text() : null;
    try {
      return Response.json(call(method, url, json<RequestData>(body, {}), new Headers(init?.headers).get('If-Match') ?? undefined));
    } catch (error) {
      if (!(error instanceof FixtureRefusal)) throw error;
      return Response.json({ error: error.message }, { status: error.status });
    }
  };
}
