// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { ClassificationTreesPage } from './ClassificationTreesPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));
const access = vi.hoisted(() => ({ permissions: ['core.catalog.read', 'core.catalog.edit'] }));
vi.mock('@/shared/api/access', () => ({ useCan: () => ({ permission: (right: string) => access.permissions.includes(right) }) }));

const trees = [{ code: 'equipment', label: 'Оборудование' }, { code: 'locations', label: 'Места хранения' }];
const groups = [
  { id: 'root', name: 'Электрика', parentId: null, path: ['Электрика'], version: '1' },
  { id: 'child', name: 'Щиты', parentId: 'root', path: ['Электрика', 'Щиты'], version: '2' },
  { id: 'destination', name: 'Склад', parentId: null, path: ['Склад'], version: '3' },
];

function mount(query = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {
  render(<QueryClientProvider client={query}>
    <MemoryRouter initialEntries={['/common-data/classification-trees']}>
      <ClassificationTreesPage />
    </MemoryRouter>
  </QueryClientProvider>);
}

afterEach(() => {
  cleanup();
  vi.resetAllMocks();
  access.permissions = ['core.catalog.read', 'core.catalog.edit'];
});

it('читает деревья без прав на типы, показывает ошибку группы и перечитывает по кнопке', async () => {
  access.permissions = ['core.catalog.read'];
  let unavailable = true;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/classification-trees') return { data: trees };
    if (unavailable) throw new Error('Ошибка чтения');
    return { data: groups };
  });
  mount();
  fireEvent.click(await screen.findByRole('button', { name: /Оборудование/ }, { timeout: 5000 }));
  expect(await screen.findByRole('alert')).toBeTruthy();
  unavailable = false;
  fireEvent.click(screen.getByRole('button', { name: 'Повторить чтение' }));
  expect(await screen.findByRole('button', { name: 'Раскрыть Электрика' })).toBeTruthy();
  expect(screen.getByText('Только чтение')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Новая группа' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Настроить перечисление' })).toBeNull();
  expect(vi.mocked(apiClient.get).mock.calls.some(([path]) => path === '/enum-types')).toBe(false);
});

it.each([false, true])('показывает переход к настройке только с правом типы изменять: %s', async canEdit => {
  access.permissions = ['core.catalog.read', 'core.types.read', ...(canEdit ? ['core.types.edit'] : [])];
  const query = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
  query.setQueryData(['enumTypes'], [{ id: 'classification-enum', code: 'classification-tree' }]);
  vi.mocked(apiClient.get).mockResolvedValue({ data: trees });
  mount(query);
  await screen.findByRole('button', { name: /Оборудование/ });
  const control = screen.queryByRole('button', { name: 'Настроить перечисление' });
  expect(!!control).toBe(canEdit);
});

it('находит группу по полному пути, сохраняет правку с версией и возвращает фокус', async () => {
  vi.mocked(apiClient.get).mockResolvedValueOnce({ data: trees }).mockResolvedValue({ data: groups });
  vi.mocked(apiClient.put).mockResolvedValue({ data: groups[1] });
  mount();
  const opener = await screen.findByRole('button', { name: /Оборудование/ });
  opener.focus();
  fireEvent.click(opener);
  const search = await screen.findByRole('textbox', { name: 'Поиск групп в дереве' });
  fireEvent.change(search, { target: { value: 'Электрика/Щиты' } });
  fireEvent.click(await screen.findByRole('button', { name: 'Изменить группу Электрика / Щиты' }));
  const dialog = await screen.findByRole('dialog', { name: 'Изменить группу' });
  expect(within(dialog).getByRole('textbox', { name: 'Название группы' })).toBeTruthy();
  fireEvent.change(within(dialog).getByRole('textbox', { name: 'Название группы' }), { target: { value: 'Щиты и шкафы' } });
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить группу' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    '/classification-trees/groups/child', { name: 'Щиты и шкафы', parentId: 'root' },
    { params: { tree: 'equipment' }, headers: { 'If-Match': '2' } },
  ));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  fireEvent.click(screen.getByRole('button', { name: 'Закрыть дерево' }));
  await waitFor(() => expect(document.activeElement).toBe(opener));
});
