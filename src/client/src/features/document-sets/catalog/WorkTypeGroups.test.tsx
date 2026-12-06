// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { WorkTypeGroupFilter } from './WorkTypeGroupFilter';
import { WorkTypeMemberships } from './WorkTypeGroupForms';
import type { ReactNode } from 'react';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));

const groups = [
  { id: 'outside', name: 'Кабели', parentId: 'exterior', path: ['Наружные сети', 'Кабели'], version: '1' },
  { id: 'inside', name: 'Кабели', parentId: 'interior', path: ['Внутренние сети', 'Кабели'], version: '2' },
];

beforeEach(() => {
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/work-types/groups') return { data: groups };
    if (path === '/work-types/w1/groups') return { data: { version: '3', groupIds: ['outside', 'inside'] } };
    throw new Error(`Неожиданный адрес ${path}`);
  });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount(node: ReactNode) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<QueryClientProvider client={qc}>{node}</QueryClientProvider>);
}

it('показывает дерево в боковой панели и закрывает её после выбора ветки', async () => {
  const pick = vi.fn();
  mount(<WorkTypeGroupFilter branch="" onPick={pick} canEdit={false} />);
  fireEvent.click(screen.getByRole('button', { name: 'Группы видов работ' }));
  const tree = await screen.findByRole('dialog', { name: 'Группы видов работ' });
  const cables = await within(tree).findAllByRole('button', { name: 'Кабели' });
  expect(cables).toHaveLength(2);
  expect(within(tree).queryByRole('button', { name: 'Добавить группу' })).toBeNull();
  expect(within(tree).queryByRole('button', { name: /^Изменить группу/ })).toBeNull();
  fireEvent.click(cables[1]);
  expect(pick).toHaveBeenCalledWith('inside');
  await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Группы видов работ' })).toBeNull());
});

it('снимает ровно одну группу по полному пути и отправляет версию набора', async () => {
  mount(<WorkTypeMemberships id="w1" name="Прокладка кабеля" canEdit />);
  expect(await screen.findByText('Наружные сети / Кабели')).toBeTruthy();
  expect(screen.getByText('Внутренние сети / Кабели')).toBeTruthy();
  vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { version: '4', groupIds: ['outside'] } });
  fireEvent.click(screen.getByRole('button', { name: 'Изменить назначения' }));
  const dialog = await screen.findByRole('dialog', { name: 'Группы · Прокладка кабеля' });
  fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Внутренние сети / Кабели' }));
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/work-types/w1/groups',
    { groupIds: ['outside'] }, { headers: { 'If-Match': '3' } }));
  await waitFor(() => expect(screen.queryByText('Внутренние сети / Кабели')).toBeNull());
  expect(screen.getByText('Наружные сети / Кабели')).toBeTruthy();
});
