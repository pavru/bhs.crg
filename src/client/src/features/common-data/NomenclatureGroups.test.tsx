// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { ReactNode } from 'react';
import { apiClient } from '@/shared/api/client';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { NomenclatureGroupSheet } from './NomenclatureGroupSheet';
import { NomenclatureMemberships } from './NomenclatureMemberships';
import { CatalogResource } from '../document-sets/catalog/CatalogResource';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));
const permission = vi.hoisted(() => ({ readOnly: false }));
vi.mock('@/shared/api/access', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/access')>(),
  useCan: () => ({ permission: (right: string) => !permission.readOnly || right === 'core.catalog.read' }),
}));

const groups = [
  { id: 'outside', parentId: null, name: 'Электромонтаж', path: ['Электромонтаж'], version: '1' },
  { id: 'fast', parentId: 'outside', name: 'Крепёж', path: ['Электромонтаж', 'Крепёж'], version: '2' },
  { id: 'inside', parentId: null, name: 'Слаботочные системы', path: ['Слаботочные системы'], version: '3' },
  { id: 'low', parentId: 'inside', name: 'Крепёж', path: ['Слаботочные системы', 'Крепёж'], version: '4' },
];
let current = { positionId: 'card', groupIds: ['fast', 'low'], version: '5', ineligibility: 'outside-family' };

beforeEach(() => {
  permission.readOnly = false;
  current = { positionId: 'card', groupIds: ['fast', 'low'], version: '5', ineligibility: 'outside-family' };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/nomenclature/groups') return { data: groups };
    if (path === '/nomenclature/card/groups') return { data: current };
    throw new Error(`Неожиданный адрес ${path}`);
  });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount(node: ReactNode, path = '/') {
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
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

it('показывает системную номенклатуру и карточку читателю без схем типов', async () => {
  permission.readOnly = true;
  const card = { id: 'card', compositeTypeId: 'type', displayName: 'Скоба монтажная',
    data: {}, aliases: [], scope: 'System', scopeId: null, archived: false, version: '1' };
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
  mount(<CatalogResource scope="System" scopeId={null} allDocTypes={[]} />, '/common-data?type=__nomenclature__');
  fireEvent.click(await screen.findByText('Скоба монтажная'));
  const dialog = await screen.findByRole('dialog', { name: 'Карточка записи' });
  expect(await within(dialog).findByText('Электромонтаж / Крепёж')).toBeTruthy();
  expect(within(dialog).queryByRole('button', { name: 'Изменить группы' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Управление группами' })).toBeNull();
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
  fireEvent.change(within(sheet).getByLabelText('Название группы'), { target: { value: 'Старая правка' } });
  fireEvent.click(within(sheet).getByRole('button', { name: 'Сохранить группу' }));
  version = '7';
  fireEvent.click(await within(sheet).findByRole('button', { name: 'Перечитать группу' }));
  const name = await within(sheet).findByDisplayValue('Монтаж и кабели');
  fireEvent.change(name, { target: { value: 'Новая правка' } });
  fireEvent.click(within(sheet).getByRole('button', { name: 'Сохранить группу' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/nomenclature/groups/outside',
    { name: 'Новая правка', parentId: null }, { headers: { 'If-Match': '7' } }));
});
