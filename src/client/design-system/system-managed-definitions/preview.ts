import { createContext } from 'react';
import { definitionIds } from './runtime-fixtures';

export const protectionVariant = location.pathname.endsWith('/system-managed-definitions.html')
  ? new URLSearchParams(location.search).get('page') : 'a';
export const inlineProtection = protectionVariant !== 'b' && protectionVariant !== 'c';
export const NoticeSlot = createContext<{
  element: HTMLSpanElement | null;
  attach: (element: HTMLSpanElement | null) => void;
} | null>(null);

export const fixtures = [
  { name: 'Группа', key: 'group', to: '/composite-types' },
  { name: 'Комплект оборудования', key: 'ordinary', to: '/composite-types' },
  { name: 'Позиция сметы', key: 'estimate', to: '/composite-types' },
  { name: 'Акт осмотра оборудования', key: 'document', to: '/document-types' },
  { name: 'Дерево групп', key: 'tree', to: '/field-types', mode: 'enum' },
  { name: 'Метка валюты', key: 'money', to: '/field-types', mode: 'primitive' },
] as const;

export function initialDefinitionRoute(params: URLSearchParams) {
  if (params.get('view') === 'mapping') return '/field-mapping';
  const key = params.get('type') ?? 'group';
  const entry = fixtures.find(fixture => fixture.key === key || definitionIds[fixture.key] === key) ?? fixtures[0];
  return fixtureRoute(entry);
}

export function fixtureRoute(entry: typeof fixtures[number]) {
  const params = new URLSearchParams({ type: definitionIds[entry.key] });
  if ('mode' in entry) params.set('mode', entry.mode);
  return entry.to + '?' + params.toString();
}
