// @vitest-environment jsdom
import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { ACCESS_KEY } from '@/shared/api/access';
import { apiClient } from '@/shared/api/client';
import { CatalogTransitionAction } from './CatalogTransitionAction';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));

const commonRights = ['core.catalog.read', 'core.types.edit'];
const nomenclature = '/document-types/core-catalog-transition/nomenclature';
const workTypes = '/document-types/core-catalog-transition/work-types';
const reason = 'Корень единиц неоднозначен.';
const preview = {
  rootId: 'root', version: 'v1', reason, canSelectUnits: true,
  schemas: [{ id: 'root', name: 'Основной тип' }, { id: 'subtype', name: 'Подтип' }],
  groups: [{ value: 'уп.', state: 'ambiguous', cards: [
    { id: 'row1', typeId: 'subtype', name: 'Архивная карточка', archived: true, field: 'Единица' },
  ], candidates: [{ id: 'unit1', name: 'Упаковка' }, { id: 'unit2', name: 'Пачка' }] }],
};

function mount(permissions: string[]) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
  client.setQueryData(ACCESS_KEY, { permissions, modules: [] });
  render(<QueryClientProvider client={client}><MemoryRouter>
    <CatalogTransitionAction />
  </MemoryRouter></QueryClientProvider>);
  return client;
}

function launcher() {
  return screen.getByRole('button', { name: 'Сверка справочников' });
}

afterEach(() => { cleanup(); onlineManager.setOnline(true); vi.resetAllMocks(); });

it.each([
  ['core.catalog.edit', 'core.types.edit'],
  ['core.catalog.edit', 'core.catalog.read'],
  commonRights,
])('скрывает вход, когда не хватает одного из обязательных прав (%j)', (...permissions) => {
  mount(permissions);
  expect(screen.queryByRole('button', { name: 'Сверка справочников' })).toBeNull();
  expect(apiClient.get).not.toHaveBeenCalled();
});

it('выбирает доступное семейство и показывает причины, подтип и архив', async () => {
  vi.mocked(apiClient.get).mockResolvedValue({ data: preview });
  mount([...commonRights, 'core.worktypes.edit', 'core.units.edit']);
  fireEvent.click(launcher());
  expect(await screen.findByText(reason)).toBeTruthy();
  expect(screen.queryByRole('radio')).toBeNull();
  expect(apiClient.get).toHaveBeenCalledExactlyOnceWith(workTypes, { signal: expect.any(AbortSignal) });
  fireEvent.click(screen.getByRole('button', { name: /«уп\.»/ }));
  const detail = screen.getByRole('heading', { name: 'Единица «уп.»' });
  await waitFor(() => expect(document.activeElement).toBe(detail));
  expect(screen.getByText('Архивная карточка · Архив')).toBeTruthy();
  expect(screen.getByText('Подтип · Поле «Единица»')).toBeTruthy();
  expect(screen.getByText('Упаковка')).toBeTruthy();
  expect(screen.getByText('Пачка')).toBeTruthy();
});

it('убирает старые группы на время перечитывания и после отказа, затем показывает пустую очередь', async () => {
  let fail: (reason: unknown) => void = () => {};
  vi.mocked(apiClient.get)
    .mockResolvedValueOnce({ data: preview })
    .mockImplementationOnce(() => new Promise((_, reject) => { fail = reject; }))
    .mockResolvedValueOnce({ data: { ...preview, groups: [], reason: null } });
  mount([...commonRights, 'core.catalog.edit']);
  fireEvent.click(launcher());
  expect(await screen.findByText(reason)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Повторить проверку' }));
  expect(await screen.findByText('Сверяем типы и карточки, включая архив…')).toBeTruthy();
  expect(screen.queryByRole('navigation', { name: 'Очередь сверки' })).toBeNull();
  fail({ response: { data: { detail: 'Чтение недоступно' } } });
  expect((await screen.findByRole('alert')).textContent).toBe('Чтение недоступно');
  expect(screen.queryByText(reason)).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Повторить чтение' }));
  expect(await screen.findByText('Текстовых единиц для сверки нет.')).toBeTruthy();
  expect(vi.mocked(apiClient.get).mock.calls.map(([path]) => path)).toEqual(Array(3).fill(nomenclature));
});

it('после переключения показывает только ответ выбранного семейства', async () => {
  let finish: (response: unknown) => void = () => {};
  vi.mocked(apiClient.get)
    .mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
    .mockResolvedValueOnce({ data: { ...preview, groups: [], reason: null } });
  mount([...commonRights, 'core.catalog.edit', 'core.worktypes.edit']);
  fireEvent.click(launcher());
  const dialog = within(screen.getByRole('dialog'));
  fireEvent.click(dialog.getByRole('radio', { name: 'Виды работ' }));
  expect(await dialog.findByText('Текстовых единиц для сверки нет.')).toBeTruthy();
  finish({ data: preview });
  expect(vi.mocked(apiClient.get).mock.calls.map(([path]) => path)).toEqual([nomenclature, workTypes]);
  expect(vi.mocked(apiClient.get).mock.calls[0][1]?.signal?.aborted).toBe(true);
  expect(dialog.queryByText(reason)).toBeNull();
});

it.each([false, true])('показывает паузу без сети и возобновляет чтение, повторное: %s', async refresh => {
  vi.mocked(apiClient.get).mockResolvedValue({ data: preview });
  mount([...commonRights, 'core.catalog.edit']);
  if (refresh) {
    fireEvent.click(launcher());
    await screen.findByText(reason);
  }

  onlineManager.setOnline(false);
  if (refresh) fireEvent.click(screen.getByRole('button', { name: 'Повторить проверку' }));
  else fireEvent.click(launcher());
  expect(await screen.findByText('Нет подключения. Сверка возобновится после восстановления связи.')).toBeTruthy();
  expect(screen.queryByRole('navigation', { name: 'Очередь сверки' })).toBeNull();
  expect(screen.queryByText('Сверяем типы и карточки, включая архив…')).toBeNull();
  expect(apiClient.get).toHaveBeenCalledTimes(refresh ? 1 : 0);

  onlineManager.setOnline(true);
  expect(await screen.findByText(reason)).toBeTruthy();
  expect(apiClient.get).toHaveBeenCalledTimes(refresh ? 2 : 1);
});

it('объясняет 403 без тела и перечитывает после восстановления доступа', async () => {
  vi.mocked(apiClient.get)
    .mockResolvedValueOnce({ data: preview })
    .mockRejectedValueOnce({ isAxiosError: true, message: 'Request failed with status code 403', response: { status: 403, data: '' } })
    .mockResolvedValueOnce({ data: preview });
  mount([...commonRights, 'core.catalog.edit']);
  fireEvent.click(launcher());
  await screen.findByText(reason);
  fireEvent.click(screen.getByRole('button', { name: 'Повторить проверку' }));
  expect((await screen.findByRole('alert')).textContent).toBe('Недостаточно прав для сверки этого справочника.');
  expect(screen.queryByText(reason)).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Повторить чтение' }));
  expect(await screen.findByText(reason)).toBeTruthy();
});

it.each([
  ['Провод', 'Провод'],
  ['Провод медный', 'Провод  медный'],
  ['Провод\u00a0медный', 'Провод  медный'],
])('считает карточку с двумя полями один раз и различает тёзок по ID (%s / %s)', async (name, twinName) => {
  const group = preview.groups[0];
  const card = { ...group.cards[0], name, archived: false };
  vi.mocked(apiClient.get).mockResolvedValue({ data: { ...preview, groups: [
    { ...group, value: 'шт.', state: 'ambiguous-field', cards: [card, { ...card, field: 'Единица склада' }] },
    { ...group, value: 'м', cards: [card, { ...card, id: 'row2', name: twinName }] },
  ] } });
  mount([...commonRights, 'core.catalog.edit']);
  fireEvent.click(launcher());

  const first = await screen.findByRole('button', { name: /«шт\.»/ });
  expect(within(first).getByText(/записей: 1/)).toBeTruthy();
  fireEvent.click(first);
  expect(screen.getByRole('heading', { name: 'Карточки · 1' })).toBeTruthy();
  expect(screen.getByText('Подтип · Поля «Единица», «Единица склада»')).toBeTruthy();
  expect(screen.getAllByRole('listitem')).toHaveLength(1);

  const second = screen.getByRole('button', { name: /«м»/ });
  expect(within(second).getByText(/записей: 2/)).toBeTruthy();
  fireEvent.click(second);
  expect(screen.getByRole('heading', { name: 'Карточки · 2' })).toBeTruthy();
  expect(screen.getAllByRole('listitem').map(row => row.firstChild?.textContent)).toEqual([name, twinName]);
  expect(screen.getByText('ID row1')).toBeTruthy();
  expect(screen.getByText('ID row2')).toBeTruthy();
});

it('повторяет ту же команду после потери ответа и показывает серверный черновик после открытия', async () => {
  const group = preview.groups[0];
  const missing = { ...group, value: 'компл.', state: 'missing', candidates: [] };
  const initial = { ...preview, groups: [missing], decisions: [] };
  const saved = { ...initial, version: 'v2', decisions: [
    { cardId: group.cards[0].id, field: group.cards[0].field, value: missing.value, unitId: null },
  ] };
  vi.mocked(apiClient.get).mockResolvedValueOnce({ data: initial }).mockResolvedValue({ data: saved });
  vi.mocked(apiClient.post).mockRejectedValueOnce(new Error('Ответ потерян')).mockResolvedValueOnce({});
  mount([...commonRights, 'core.catalog.edit', 'core.units.edit']);
  fireEvent.click(launcher());
  fireEvent.click(await screen.findByRole('button', { name: /«компл\.»/ }));
  fireEvent.click(screen.getByRole('button', { name: 'Согласовать создание' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Повторить сохранение' }));
  expect(await screen.findByText('Сохранено в черновике: 1 из 1')).toBeTruthy();
  const calls = vi.mocked(apiClient.post).mock.calls;
  expect(calls).toHaveLength(2);
  expect(calls[0]).toEqual([`${nomenclature}/decisions`, {
    operationId: expect.any(String), decisions: [{ value: missing.value, unitId: null }],
  }, { headers: { 'If-Match': 'v1' } }]);
  expect(calls[1]).toEqual(calls[0]);
  fireEvent.click(screen.getByRole('button', { name: 'Закрыть' }));
  fireEvent.click(launcher());
  fireEvent.click(await screen.findByRole('button', { name: /«компл\.».*Решение сохранено/ }));
  expect(screen.getByRole('button', { name: 'Создание согласовано' })).toHaveProperty('disabled', true);
});

it('показывает сохранённый выбор карточки отдельно от решения для оставшейся строки', async () => {
  const original = preview.groups[0];
  const first = original.cards[0];
  const next = { ...first, id: 'row2', name: 'Новая карточка', archived: false };
  const existing = { cardId: first.id, field: first.field, value: original.value, unitId: 'unit1' };
  const initial = { ...preview, groups: [{ ...original, cards: [first, next] }], decisions: [existing] };
  const saved = { ...initial, version: 'v2', decisions: [existing, { ...existing, cardId: next.id, unitId: 'unit2' }] };
  vi.mocked(apiClient.get).mockResolvedValueOnce({ data: initial }).mockResolvedValue({ data: saved });
  vi.mocked(apiClient.post).mockResolvedValueOnce({});
  mount([...commonRights, 'core.catalog.edit', 'core.units.edit']);
  fireEvent.click(launcher());
  fireEvent.click(await screen.findByRole('button', { name: /«уп\.»/ }));
  const rows = screen.getAllByRole('listitem');
  expect(within(rows[0]).getByText('В черновике: Упаковка')).toBeTruthy();
  expect(within(rows[1]).getByText('Требует решения')).toBeTruthy();
  const choices = screen.getByRole('radiogroup', { name: 'Выбрать единицу для оставшихся карточек' });
  fireEvent.click(within(choices).getByRole('radio', { name: /Пачка/ }));
  expect(await screen.findByText('Сохранено в черновике: 2 из 2')).toBeTruthy();
  const confirmed = screen.getAllByRole('listitem');
  expect(within(confirmed[0]).getByText('В черновике: Упаковка')).toBeTruthy();
  expect(within(confirmed[1]).getByText('В черновике: Пачка')).toBeTruthy();
});
