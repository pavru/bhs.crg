// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { ReactNode } from 'react';
import { apiClient } from '@/shared/api/client';
import { useCreateCommonDataEntry } from '@/shared/api/commonData';
import { CLASSIFICATION_GROUP_TYPE_ID } from '@/shared/api/classificationTrees';
import { NO_NOMENCLATURE_GROUP, useNomenclatureBranch } from '@/shared/api/nomenclatureGroups';
import type { CommonDataEntry, DocumentType } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { NomenclatureGroupSheet } from './NomenclatureGroupSheet';
import { NomenclatureMemberships } from './NomenclatureMemberships';
import { CatalogResource } from '../document-sets/catalog/CatalogResource';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn(), put: vi.fn() } }));
const permission = vi.hoisted(() => ({ allowed: undefined as string[] | undefined }));
vi.mock('@/shared/api/access', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/access')>(),
  useCan: () => ({ permission: (right: string) => permission.allowed?.includes(right) ?? true }),
}));

const groups = [
  { id: 'outside', parentId: null, name: 'Электромонтаж', path: ['Электромонтаж'], version: '1' },
  { id: 'fast', parentId: 'outside', name: 'Крепёж', path: ['Электромонтаж', 'Крепёж'], version: '2' },
  { id: 'inside', parentId: null, name: 'Слаботочные системы', path: ['Слаботочные системы'], version: '3' },
  { id: 'low', parentId: 'inside', name: 'Крепёж', path: ['Слаботочные системы', 'Крепёж'], version: '4' },
];
let current = { positionId: 'card', groupIds: ['fast', 'low'], version: '5', ineligibility: 'outside-family' };

beforeEach(() => {
  permission.allowed = undefined;
  current = { positionId: 'card', groupIds: ['fast', 'low'], version: '5', ineligibility: 'outside-family' };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/nomenclature/groups') return { data: groups };
    if (path === '/nomenclature/card/groups') return { data: current };
    throw new Error(`Неожиданный адрес ${path}`);
  });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount(node: ReactNode, path = '/', cache = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {
  return render(<QueryClientProvider client={cache}><MemoryRouter initialEntries={[path]}>
    <SnackbarProvider>{node}</SnackbarProvider>
  </MemoryRouter></QueryClientProvider>);
}

it('раскрывает дерево в листе, ищет по пути и выбирает ветку без записи', async () => {
  const pick = vi.fn();
  mount(<NomenclatureGroupSheet branch="" onPick={pick} canEdit={false} />);
  fireEvent.click(screen.getByRole('button', { name: 'Ветка: Все позиции' }));
  const dialog = await screen.findByRole('dialog', { name: 'Фильтр по ветке' });
  const reveal = await within(dialog).findByRole('button', { name: 'Раскрыть Электромонтаж' });
  expect(reveal.getAttribute('aria-expanded')).toBe('false');
  fireEvent.click(reveal);
  expect(await within(dialog).findByText('Электромонтаж / Крепёж')).toBeTruthy();
  fireEvent.change(within(dialog).getByRole('textbox', { name: 'Поиск групп в дереве' }),
    { target: { value: 'Слаботочные системы/Крепёж' } });
  fireEvent.click(await within(dialog).findByText('Слаботочные системы / Крепёж'));
  expect(pick).toHaveBeenCalledWith('low');
  expect(apiClient.put).not.toHaveBeenCalled();
});

it('снимает только одно сохранённое назначение карточки вне семейства', async () => {
  mount(<NomenclatureMemberships id="card" name="Скоба монтажная" />);
  vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { ...current, groupIds: ['low'], version: '6' } });
  fireEvent.click(await screen.findByRole('button', { name: 'Снять назначения' }));
  const dialog = await screen.findByRole('dialog', { name: 'Группы · Скоба монтажная' });
  expect(within(dialog).getAllByRole('checkbox')).toHaveLength(2);
  fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Электромонтаж / Крепёж' }));
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить назначения' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/nomenclature/card/groups',
    { groupIds: ['low'] }, { headers: { 'If-Match': '5' } }));
  await waitFor(() => expect(screen.queryByText('Электромонтаж / Крепёж')).toBeNull());
  expect(screen.getByText('Слаботочные системы / Крепёж')).toBeTruthy();
});

it('после конфликта перечитывает набор и ждёт нового подтверждения', async () => {
  mount(<NomenclatureMemberships id="card" name="Скоба монтажная" />);
  fireEvent.click(await screen.findByRole('button', { name: 'Снять назначения' }));
  const dialog = await screen.findByRole('dialog', { name: 'Группы · Скоба монтажная' });
  fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Электромонтаж / Крепёж' }));
  current = { ...current, version: '6', groupIds: ['fast'] };
  vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: { error: 'Назначения изменились.' } } });
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить назначения' }));
  expect((await within(dialog).findByRole('alert')).textContent).toContain('Назначения изменились');
  expect((within(dialog).getByRole('checkbox', { name: 'Электромонтаж / Крепёж' }) as HTMLInputElement).checked).toBe(true);
  expect((within(dialog).getByRole('button', { name: 'Сохранить назначения' }) as HTMLButtonElement).disabled).toBe(true);
  expect(apiClient.put).toHaveBeenCalledTimes(1);
});

const systemCard: CommonDataEntry = { id: 'card', compositeTypeId: 'type', displayName: 'Скоба монтажная',
  data: { Маркировка: 'М16' }, aliases: ['Скоба'], scope: 'System', scopeId: null,
  archived: false, version: '1', createdAt: '', updatedAt: '' };

function mockCatalog(card: CommonDataEntry) {
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/nomenclature/groups/context') {
      return { data: { status: 'ready', rootTypeId: 'type', types: [{ id: 'type', name: 'Материал' }] } };
    }
    if (path === '/common-data' || path === '/common-data/for-scope') return { data: [card] };
    if (path === '/common-data/card') return { data: card };
    if (path === '/nomenclature/card/groups') return { data: { ...current, ineligibility: null } };
    if (path === '/nomenclature/groups') return { data: groups };
    return { data: [] };
  });
}

it('показывает системную номенклатуру и кнопку выхода читателю без схем типов', async () => {
  permission.allowed = ['core.catalog.read'];
  mockCatalog(systemCard);
  mount(<CatalogResource scope="System" scopeId={null} allDocTypes={[]} />, '/common-data?type=__nomenclature__');
  fireEvent.click(await screen.findByText('Скоба монтажная'));
  const dialog = await screen.findByRole('dialog', { name: 'Карточка записи' });
  expect(await within(dialog).findByText('Электромонтаж / Крепёж')).toBeTruthy();
  expect(within(dialog).queryByRole('button', { name: 'Изменить группы' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Управление группами' })).toBeNull();
  fireEvent.click(within(dialog).getByRole('button', { name: 'Отмена' }));
  await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Карточка записи' })).toBeNull());
});

it('сохраняет разрешённую правку имени системной записи без схемы и передаёт прежние данные', async () => {
  permission.allowed = ['core.catalog.read', 'core.catalog.edit'];
  mockCatalog(systemCard);
  vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { ...systemCard, version: '2' } });
  mount(<CatalogResource scope="System" scopeId={null} allDocTypes={[]} />, '/common-data?type=__nomenclature__');
  fireEvent.click(await screen.findByText('Скоба монтажная'));
  const dialog = await screen.findByRole('dialog', { name: 'Редактировать запись' });
  fireEvent.change(await within(dialog).findByLabelText('Наименование'), { target: { value: 'Скоба М16' } });
  fireEvent.click(within(dialog).getByRole('button', { name: /^Сохранить$/ }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/common-data/card',
    { displayName: 'Скоба М16', aliases: ['Скоба'], data: JSON.stringify(systemCard.data) },
    { headers: { 'If-Match': '1' } }));
});

it('оставляет корневой тип в навигации стройки при сохранённом контексте системного каталога', async () => {
  const type: DocumentType = { id: 'type', name: 'Материал', code: 'Материал', kind: 'Composite', isAbstract: false,
    allowsProxy: false, parentId: null, module: 'core', storage: 'SharedObject', editLevel: 'Open',
    visibility: 'Shared', readChannels: [], schema: {}, pluginBindings: {}, group: null, createdAt: '', updatedAt: '' };
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  cache.setQueryData(['nomenclature-groups', 'context'], {
    status: 'ready', rootTypeId: type.id, types: [{ id: type.id, name: type.name }],
  });
  mockCatalog({ ...systemCard, scope: 'Construction', scopeId: 'site' });
  mount(<CatalogResource scope="Construction" scopeId="site" allDocTypes={[type]} />, '/', cache);
  const typesRail = screen.getByRole('complementary');
  fireEvent.click(await within(typesRail).findByText('Материал'));
  expect(await screen.findByRole('button', { name: /Скоба монтажная/ })).toBeTruthy();
  expect(apiClient.get).not.toHaveBeenCalledWith('/nomenclature/groups/context', expect.anything());
});

it('в общем каталоге предлагает обычные записи, а узлы классификации оставляет в деревьях', async () => {
  const material: DocumentType = { id: 'type', name: 'Материал', code: 'Материал', kind: 'Composite', isAbstract: false,
    allowsProxy: false, parentId: null, module: 'core', storage: 'SharedObject', editLevel: 'Open',
    visibility: 'Shared', readChannels: [], schema: {}, pluginBindings: {}, group: null, createdAt: '', updatedAt: '' };
  const group: DocumentType = { ...material, id: CLASSIFICATION_GROUP_TYPE_ID, name: 'Группа',
    code: 'ГруппаКлассификации', editLevel: 'Closed' };
  const node = { ...systemCard, id: 'group', compositeTypeId: group.id, displayName: 'Кабели из дерева' };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/nomenclature/groups/context') return { data: { status: 'role-unavailable', types: [] } };
    if (path === '/common-data' || path === '/common-data/for-scope') return { data: [systemCard, node] };
    return { data: [] };
  });
  mount(<CatalogResource scope="System" scopeId={null} allDocTypes={[material, group]} />, '/common-data?entry=group');
  const rail = screen.getByRole('complementary');
  expect(await within(rail).findByText('Материал')).toBeTruthy();
  expect(within(rail).queryByText('Группа', { exact: true })).toBeNull();
  expect(screen.queryByText(node.displayName)).toBeNull();
  expect(screen.queryByRole('dialog')).toBeNull();

  fireEvent.click(screen.getByRole('button', { name: 'Добавить запись' }));
  const editor = await screen.findByRole('dialog', { name: 'Новая запись' });
  fireEvent.click(within(editor).getByRole('button', { name: 'Тип' }));
  const picker = await screen.findByRole('dialog', { name: 'Выберите тип' });
  expect(within(picker).getByText('Материал')).toBeTruthy();
  expect(within(picker).queryByText('Группа', { exact: true })).toBeNull();
});

it('перечитывает активный отбор «Без группы» после создания системной позиции', async () => {
  let ids = ['previous'];
  vi.mocked(apiClient.get).mockImplementation(async () => ({ data: ids }));
  vi.mocked(apiClient.post).mockImplementationOnce(async () => {
    ids = [...ids, systemCard.id];
    return { data: systemCard };
  });
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const { result } = renderHook(() => ({
    ungrouped: useNomenclatureBranch(NO_NOMENCLATURE_GROUP),
    create: useCreateCommonDataEntry(),
  }), { wrapper: ({ children }) => <QueryClientProvider client={cache}>{children}</QueryClientProvider> });
  await waitFor(() => expect(result.current.ungrouped.data).toEqual(new Set(['previous'])));
  await act(async () => {
    await result.current.create.mutateAsync({ displayName: systemCard.displayName, compositeTypeId: 'type',
      data: '{}', scope: 'System' });
  });
  await waitFor(() => expect(result.current.ungrouped.data).toEqual(new Set(['previous', 'card'])));
});

it('после конфликта группы перечитывает версию до повторного сохранения', async () => {
  let version = '1';
  vi.mocked(apiClient.get).mockImplementation(async () => ({
    data: [{ ...groups[0], version, name: version === '1' ? 'Электромонтаж' : 'Монтаж и кабели' }],
  }));
  vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409,
    data: { code: 'stale-group', error: 'Группу тем временем изменили.' } } }).mockResolvedValueOnce({ data: {} });
  mount(<NomenclatureGroupSheet branch="" onPick={vi.fn()} canEdit />);
  fireEvent.click(screen.getByRole('button', { name: 'Управление группами' }));
  const sheet = await screen.findByRole('dialog', { name: 'Управление группами' });
  fireEvent.click(await within(sheet).findByRole('button', { name: 'Изменить Электромонтаж' }));
  const editor = await screen.findByRole('dialog', { name: 'Изменить группу' });
  fireEvent.change(within(editor).getByLabelText('Название группы'), { target: { value: 'Старая правка' } });
  fireEvent.click(within(editor).getByRole('button', { name: 'Сохранить группу' }));
  version = '7';
  fireEvent.click(await within(editor).findByRole('button', { name: 'Перечитать группу' }));
  const name = await screen.findByDisplayValue('Монтаж и кабели');
  fireEvent.change(name, { target: { value: 'Новая правка' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить группу' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/nomenclature/groups/outside',
    { name: 'Новая правка', parentId: null }, { headers: { 'If-Match': '7' } }));
});
