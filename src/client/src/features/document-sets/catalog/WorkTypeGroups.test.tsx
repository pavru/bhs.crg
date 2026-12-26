// @vitest-environment jsdom
import { focusManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { CommonDataEntry } from '@/shared/api/types';
import { WorkTypeGroupFilter } from './WorkTypeGroupFilter';
import { EditWorkTypeGroup, WorkTypeMemberships } from './WorkTypeGroupForms';
import { WorkTypeGroupTable } from './WorkTypeGroupTable';
import type { ReactNode } from 'react';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));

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
afterEach(() => { cleanup(); focusManager.setFocused(undefined); vi.clearAllMocks(); });

function mount(node: ReactNode) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return { ...render(<QueryClientProvider client={qc}><MemoryRouter>{node}</MemoryRouter></QueryClientProvider>), qc };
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

it('после 409 повторно открывает группу с актуальной версией', async () => {
  let version = '1';
  vi.mocked(apiClient.get).mockImplementation(async () => ({
    data: [{ ...groups[0], parentId: null, version }],
  }));
  vi.mocked(apiClient.put)
    .mockRejectedValueOnce({ response: { status: 409, data: { error: 'Группу тем временем изменили.' } } })
    .mockResolvedValueOnce({ data: {} });
  mount(<WorkTypeGroupFilter branch="" onPick={vi.fn()} canEdit />);

  async function edit() {
    fireEvent.click(screen.getByRole('button', { name: 'Группы видов работ' }));
    const tree = await screen.findByRole('dialog', { name: 'Группы видов работ' });
    const button = await within(tree).findByRole('button', { name: /Изменить группу/ });
    await waitFor(() => expect(button.hasAttribute('disabled')).toBe(false));
    fireEvent.click(button);
    return await screen.findByRole('dialog', { name: 'Редактировать группу' });
  }

  const stale = await edit();
  version = '4';
  fireEvent.change(within(stale).getByLabelText('Название группы'), { target: { value: 'Силовые кабели' } });
  fireEvent.click(within(stale).getByRole('button', { name: 'Сохранить' }));
  expect((await within(stale).findByRole('alert')).textContent).toContain('тем временем изменили');
  fireEvent.click(within(stale).getByRole('button', { name: 'Отмена' }));
  const discard = await screen.findByRole('alertdialog', { name: 'Закрыть без сохранения?' });
  fireEvent.click(within(discard).getByRole('button', { name: 'Закрыть' }));
  await screen.findByRole('button', { name: 'Группы видов работ' });
  const current = await edit();
  fireEvent.change(within(current).getByLabelText('Название группы'), { target: { value: 'Силовые кабели' } });
  fireEvent.click(within(current).getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/work-types/groups/outside',
    { name: 'Силовые кабели', parentId: null }, { headers: { 'If-Match': '4' } }));
});

it('просит отдельно снять прежнее назначение перед повтором архива', async () => {
  const archive = vi.fn();
  const original = vi.mocked(apiClient.get).getMockImplementation()!;
  let version = '3';
  let readUnavailable = false;
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path !== '/work-types/w1/groups') return original(path, config);
    if (readUnavailable) throw { response: { status: 503, data: { error: 'Чтение назначений недоступно.' } } };
    return { data: { version, groupIds: ['outside', 'inside'] } };
  });
  vi.mocked(apiClient.post)
    .mockRejectedValueOnce({ response: { status: 409, data: {
      error: 'Снимите назначения.', workTypes: [{ id: 'w1', name: 'Прежняя карточка', formerMember: true }],
    } } })
    .mockResolvedValueOnce({ data: {} });
  let finishRemoval!: () => void;
  vi.mocked(apiClient.put)
    .mockRejectedValueOnce({ response: { status: 409, data: { error: 'Назначения изменились.' } } })
    .mockImplementationOnce(() => new Promise(resolve => {
      finishRemoval = () => resolve({ data: { version: '5', groupIds: ['inside'] } });
    }));
  const { qc } = mount(<EditWorkTypeGroup group={groups[0]} groups={groups} initialParent="" onClose={vi.fn()} onArchive={archive} />);
  fireEvent.click(screen.getByRole('button', { name: 'В архив' }));
  fireEvent.click(screen.getByRole('button', { name: 'Подтвердить архивирование' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Снять прежнее назначение · Прежняя карточка' }));
  const detach = await screen.findByRole('button', { name: 'Подтвердить снятие' });
  expect(apiClient.put).not.toHaveBeenCalled();
  fireEvent.click(detach);
  const reload = await screen.findByRole('button', { name: 'Перечитать назначения' });
  expect(screen.getByText('Назначения изменились.').getAttribute('role')).toBe('alert');
  expect(apiClient.put).toHaveBeenLastCalledWith('/work-types/w1/groups',
    { groupIds: ['inside'] }, { headers: { 'If-Match': '3' } });
  readUnavailable = true;
  fireEvent.click(reload);
  expect((await screen.findByText('Чтение назначений недоступно.')).getAttribute('role')).toBe('alert');
  expect(screen.queryByText('Назначения изменились.')).toBeNull();
  expect(screen.queryByRole('button', { name: 'Подтвердить снятие' })).toBeNull();

  focusManager.setFocused(false);
  let rejectBackgroundRead!: (error: unknown) => void;
  const backgroundFailure = vi.fn(() => new Promise((_, reject) => { rejectBackgroundRead = reject; }));
  vi.mocked(apiClient.get).mockImplementationOnce(backgroundFailure);
  focusManager.setFocused(true);
  await waitFor(() => expect(backgroundFailure).toHaveBeenCalledOnce());
  await waitFor(() => expect(reload.hasAttribute('disabled')).toBe(true));
  await act(async () => rejectBackgroundRead({ response: { status: 503, data: { error: 'Фоновое чтение недоступно.' } } }));
  await waitFor(() => expect(reload.hasAttribute('disabled')).toBe(false));
  expect(screen.getByText('Чтение назначений недоступно.').getAttribute('role')).toBe('alert');
  expect(screen.queryByText('Назначения изменились.')).toBeNull();
  expect(screen.queryByRole('button', { name: 'Подтвердить снятие' })).toBeNull();

  version = '4';
  readUnavailable = false;
  fireEvent.click(reload);
  const retry = await screen.findByRole('button', { name: 'Подтвердить снятие' });
  expect(apiClient.put).toHaveBeenCalledTimes(1);
  focusManager.setFocused(false);
  fireEvent.click(retry);
  await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/work-types/w1/groups',
    { groupIds: ['inside'] }, { headers: { 'If-Match': '4' } }));
  let finishRead!: () => void;
  const background = vi.fn(() => new Promise(resolve => {
    finishRead = () => resolve({ data: { version: '4', groupIds: ['outside', 'inside'] } });
  }));
  vi.mocked(apiClient.get).mockImplementationOnce(background);
  focusManager.setFocused(true);
  await waitFor(() => expect(background).toHaveBeenCalledWith('/work-types/w1/groups', { signal: expect.any(AbortSignal) }));
  const removed = 'Назначение снято. Можно повторить архивирование.';
  await act(async () => finishRemoval());
  await screen.findByText(removed);
  await act(async () => finishRead());
  await waitFor(() => expect(qc.isFetching()).toBe(0));
  expect(qc.getQueryData(['work-type-groups', 'assignments', 'w1'])).toEqual({ version: '5', groupIds: ['inside'] });
  expect(screen.getByText(removed)).toBeTruthy();
  expect(apiClient.post).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByRole('button', { name: 'Подтвердить архивирование' }));
  await waitFor(() => expect(archive).toHaveBeenCalledWith('outside'));
  expect(apiClient.post).toHaveBeenLastCalledWith('/work-types/groups/outside/archive', {},
    { headers: { 'If-Match': '1' } });
});

it.each([true, false])('блокирует выход и показывает 409 при фоновом 503 (GET первым: %s)', async (readFirst) => {
  const close = vi.fn();
  vi.mocked(apiClient.post).mockRejectedValueOnce({ response: { status: 409, data: {
    error: 'Снимите назначения.', workTypes: [
      { id: 'w1', name: 'Первая карточка', formerMember: true },
      { id: 'w2', name: 'Вторая карточка', formerMember: true },
    ],
  } } });
  let rejectRemoval!: (error: unknown) => void;
  vi.mocked(apiClient.put).mockReturnValueOnce(new Promise((_, reject) => { rejectRemoval = reject; }));

  mount(<EditWorkTypeGroup group={groups[0]} groups={groups} initialParent="" onClose={close} onArchive={vi.fn()} />);
  const dialog = screen.getByRole('dialog', { name: 'Редактировать группу' });
  fireEvent.click(within(dialog).getByRole('button', { name: 'В архив' }));
  fireEvent.click(within(dialog).getByRole('button', { name: 'Подтвердить архивирование' }));
  fireEvent.click(await within(dialog).findByRole('button', { name: 'Снять прежнее назначение · Первая карточка' }));
  focusManager.setFocused(false);
  fireEvent.click(await within(dialog).findByRole('button', { name: 'Подтвердить снятие' }));
  await waitFor(() => expect(dialog.getAttribute('data-modal-state')).toBe('busy'));
  const other = within(dialog).getByRole('button', { name: 'Снять прежнее назначение · Вторая карточка' });
  const cancel = within(dialog).getByRole('button', { name: 'Отмена' });
  expect(cancel.getAttribute('aria-disabled')).toBe('true');
  fireEvent.click(cancel);
  for (const button of [other, within(dialog).getByRole('button', { name: 'Сохранить' }),
    within(dialog).getByRole('button', { name: 'Подтвердить архивирование' })]) {
    expect(button.hasAttribute('disabled')).toBe(true);
    fireEvent.click(button);
  }
  fireEvent.keyDown(dialog, { key: 'Escape' });

  const first = within(dialog).getByText('Первая карточка', { selector: 'li' });
  let rejectRead!: (error: unknown) => void;
  const background = vi.fn(() => new Promise((_, reject) => { rejectRead = reject; }));
  vi.mocked(apiClient.get).mockImplementationOnce(background);
  focusManager.setFocused(true);
  await waitFor(() => expect(background).toHaveBeenCalledOnce());
  const failRead = () => rejectRead({ response: { status: 503, data: { error: 'Чтение назначений недоступно.' } } });
  if (readFirst) {
    await act(async () => failRead());
    await within(first).findByText('Чтение назначений недоступно.');
  }
  await act(async () => rejectRemoval({ response: { status: 409, data: { error: 'Назначения изменились.' } } }));
  if (!readFirst) {
    await within(first).findByText('Назначения изменились.');
    await act(async () => failRead());
  }
  const reload = await within(first).findByRole('button', { name: 'Перечитать назначения' });
  await waitFor(() => expect(reload.hasAttribute('disabled')).toBe(false));
  expect(within(first).getByRole('alert').textContent).toBe('Назначения изменились.');
  expect(close).not.toHaveBeenCalled();
  expect(vi.mocked(apiClient.get).mock.calls.map(([path]) => path)).not.toContain('/work-types/w2/groups');
  expect(apiClient.post).toHaveBeenCalledTimes(1);
  expect(apiClient.put).toHaveBeenCalledTimes(1);
  expect(other.hasAttribute('disabled')).toBe(false);
  expect(cancel.hasAttribute('aria-disabled')).toBe(false);
});

it('на уровне стройки показывает группы всех строк и выделяет открытую карточку', async () => {
  const original = vi.mocked(apiClient.get).getMockImplementation()!;
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path === '/work-types/groups/memberships') return { data: [
      { workTypeId: 'w1', groupId: 'outside' }, { workTypeId: 'w1', groupId: 'inside' },
    ] };
    return original(path, config);
  });
  const entries = [
    { id: 'w1', displayName: 'Прокладка кабеля', data: {}, archived: false },
    { id: 'w2', displayName: 'Монтаж лотков', data: {}, archived: false },
  ] as CommonDataEntry[];
  const inspect = vi.fn();
  mount(<WorkTypeGroupTable entries={entries} scope="Construction" scopeId="site" inspectedId="w1" onInspect={inspect}
    forceArchiveOpen={false} resolvePool={[]} onOpenProxy={vi.fn()} canDelete={() => false} onDelete={vi.fn()}
    deleteDisabled={false} archiveAction={() => undefined} archiveDisabled={false} />);
  expect(screen.getByRole('columnheader', { name: 'Группы' })).toBeTruthy();
  const opened = (await screen.findByText('Наружные сети / Кабели · Внутренние сети / Кабели')).closest('tr');
  expect(opened?.getAttribute('aria-current')).toBe('true');
  expect(opened?.className).toContain('--color-secondary-container');
  expect(screen.getByText('Без группы')).toBeTruthy();
  fireEvent.keyDown(screen.getByText('Монтаж лотков').closest('tr')!, { key: 'Enter' });
  expect(inspect).toHaveBeenCalledWith(entries[1], 1);
  expect(apiClient.get).toHaveBeenCalledWith('/work-types/groups/memberships', {
    params: { scope: 'Construction', scopeId: 'site' },
  });
});
