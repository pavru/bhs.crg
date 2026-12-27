// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { EstimateRevision, EstimateRow } from '@/shared/api/planningEstimates';
import type { PositionFactView, PositionProgressRow } from '@/shared/api/planningPositionProgress';
import { setFormatLocale } from '@/shared/format/format';
import { LocaleContext, SYSTEM_LOCALE } from '@/shared/hooks/useLocale';
import { NavigationGuardProvider } from '@/shared/ui/NavigationGuardProvider';
import { RevisionLines } from './RevisionLines';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));
vi.mock('./useEstimateEdit', () => ({ useEstimateEdit: () => true }));
vi.mock('@/shared/api/planningEstimates', async importOriginal => ({
  ...(await importOriginal<typeof import('@/shared/api/planningEstimates')>()),
  useUnitNames: () => new Map([['metre', 'м'], ['piece', 'шт.']]),
}));

const revision: EstimateRevision = {
  id: 'revision', number: 3, current: true, importedAt: '2026-12-01T00:00:00Z', importedBy: null,
  sourceFileName: null, schemaVersion: null, rows: 2, unmatched: 0, materialsUnmatched: 0, unitChanged: 0,
  importId: null, partial: null, frozen: { at: '2026-12-02T00:00:00Z', code: 'schedule', label: 'График' },
  distribution: { rows: 2, distributed: 0, partial: 0, whole: 0, undistributed: 2, carryOverPending: 0, changedAt: null },
  version: '1',
};
const path = '/plan/constructions/site/position-progress/allocations/shift';
const targets = [
  { revisionId: revision.id, revision: 3, estimateName: 'Металлоконструкции', assignmentId: 'aa', rowId: 'a',
    rowNumber: '18', rowName: 'Рамы', plan: 42, editable: true },
  { revisionId: revision.id, revision: 3, estimateName: 'Металлоконструкции', assignmentId: 'bb', rowId: 'b',
    rowNumber: '24', rowName: 'Кронштейны', plan: 18, editable: true },
];
const rows: EstimateRow[] = targets.map((target, index) => ({
  id: target.rowId, order: index + 1, lsrSection: null, number: target.rowNumber, numberInSection: null,
  subordinate: false, kind: 'work', rateCode: 'ФЕР', name: target.rowName, sourceVolume: index === 0 ? 0.7 : 0.3,
  sourceUnit: 'т', workTypeId: 'w1', unitId: 'metre', factor: null, volume: target.plan, planItemId: 'plan',
  marks: [], materials: [], labor: [],
}));

let view: PositionFactView;
let state: 'ok' | 'hidden';
let canAllocate: boolean;
let firstUnit: string;
let factGone: boolean;
let exactRootRestored: boolean;

function progressRow(row: typeof targets[number]): PositionProgressRow {
  const actual = state === 'hidden' || view.fact.state === 'stale' ? null
    : view.previous.find(part => part.rowId === row.rowId)?.volume ?? (view.fact.remaining === 0 ? 0 : null);
  return {
    rowId: row.rowId, unitId: row.rowId === 'a' ? firstUnit : 'metre', plan: row.plan, actual,
    percent: actual === null ? null : actual / row.plan * 100,
    state: state === 'hidden' ? state : view.fact.state === 'distributed' ? 'ok' : 'review',
    facts: state === 'hidden' || factGone ? [] : [view.fact],
  };
}

function mockSave() {
  vi.mocked(apiClient.put).mockImplementation(async (_url, data) => {
    const body = data as { parts: { assignmentId: string; volume: number }[] };
    const remaining = view.fact.accepted - body.parts.reduce((sum, part) => sum + part.volume, 0);
    view = { ...view, version: String(Number(view.version) + 1),
      previous: body.parts.map(part => ({
        ...part, rowId: targets.find(target => target.assignmentId === part.assignmentId)!.rowId, revisionId: revision.id,
      })),
      fact: { ...view.fact, remaining, state: remaining === 0 ? 'distributed' : 'unallocated' },
    };
    return { status: 204 } as never;
  });
}

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><MemoryRouter><NavigationGuardProvider>
    <LocaleContext.Provider value={['ru-RU', () => {}, 'idle']}>
      <RevisionLines revision={revision} />
    </LocaleContext.Provider>
  </NavigationGuardProvider></MemoryRouter></QueryClientProvider>);
  return client;
}

async function openSection() {
  fireEvent.click(await screen.findByRole('button', { name: /Вне разделов/ }));
}

async function openAllocation() {
  await openSection();
  fireEvent.click(await within(screen.getByRole('row', { name: /Рамы/ })).findByRole('button', { name: 'Разнести факт' }));
  return await screen.findByRole('region', { name: 'Разноска факта · Рамы' });
}

beforeEach(() => {
  setFormatLocale('ru-RU');
  view = { version: '1', targets, previous: [], fact: {
    key: 'shift', accepted: 21, remaining: 21, date: '2026-12-07', shift: 'day', sectionId: 'corp',
    sectionName: 'Корпус 1', unitId: 'metre', state: 'unallocated',
  } };
  state = 'ok';
  canAllocate = true;
  firstUnit = 'metre';
  factGone = false;
  exactRootRestored = false;
  vi.mocked(apiClient.get).mockImplementation(async (url, config) => {
    if (url === '/work-types') {
      const previous = { id: 'w1', displayName: 'Монтаж профиля' };
      const exact = { id: 'w2', displayName: 'Вид точного корня' };
      if (!exactRootRestored) return { data: [previous] } as never;
      const data = config?.params?.forSavedReferences === true ? [previous, exact] : [exact];
      return { data } as never;
    }
    if (url === path) {
      if (factGone) throw { isAxiosError: true, response: { status: 404 } };
      return { data: view } as never;
    }
    if (url.endsWith('/position-progress')) return { data: {
      constructionId: 'site', state, canAllocate,
      permission: state === 'hidden' ? 'work.facts.read' : null,
      diagnostics: null, next: null, items: targets.map(progressRow),
    } } as never;
    if (url.endsWith('/rows')) return { data: { items: [{ ...rows[0], unitId: firstUnit }, rows[1]], next: null } } as never;
    if (url.endsWith('/sections')) return { data: { items: [
      { code: null, name: null, rows: 2, unmatched: 0, materialsUnmatched: 0, units: [] },
    ] } } as never;
    throw new Error(`Неожиданный запрос: ${url}`);
  });
});
afterEach(() => { cleanup(); setFormatLocale(SYSTEM_LOCALE); vi.clearAllMocks(); });

it('показывает название сохранённого вида работы после восстановления точного корня', async () => {
  const client = mount();
  await openSection();
  const row = await screen.findByRole('row', { name: /Рамы/ });
  expect(await within(row).findByText('Монтаж профиля')).toBeTruthy();

  await act(async () => {
    exactRootRestored = true;
    await client.invalidateQueries({ queryKey: ['planning', 'work-type-names'] });
  });
  expect(within(row).getByText('Монтаж профиля')).toBeTruthy();
  expect(apiClient.get).toHaveBeenCalledWith('/work-types', {
    params: { purpose: 'display', forSavedReferences: true },
  });
});

it('показывает в строке 50%, 0% и превышение плана отдельно от исходного объёма', async () => {
  view = { ...view, previous: [{ assignmentId: 'aa', revisionId: revision.id, rowId: 'a', volume: 21 }],
    fact: { ...view.fact, remaining: 0, state: 'distributed' } };
  const client = mount();
  await openSection();
  expect(await screen.findByText('21 из 42 м · 50%')).toBeTruthy();
  expect(screen.getByText('0 из 18 м · 0%')).toBeTruthy();
  expect(screen.getByText('0,7')).toBeTruthy();
  await act(async () => {
    view = { ...view, previous: [{ ...view.previous[0], volume: 63 }] };
    await client.invalidateQueries({ queryKey: ['planning', 'revisions', revision.id, 'position-progress'] });
  });
  expect(await screen.findByText('63 из 42 м · 150%')).toBeTruthy();
});

it('в секции строки сохраняет 12, затем 12 + 9 и перепроверяет исправление до 15 м', async () => {
  mockSave();
  const client = mount();
  const panel = await openAllocation();
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(screen.getByRole('rowheader', { name: 'Кронштейны' })).toBeTruthy();
  const first = await within(panel).findByRole('textbox', { name: 'Факт строки 18, м' });
  const second = within(panel).getByRole('textbox', { name: 'Факт строки 24, м' });
  const save = within(panel).getByRole('button', { name: 'Сохранить разноску' });
  fireEvent.change(first, { target: { value: '12' } });
  fireEvent.click(save);
  await within(panel).findByText('Зачтено 12 м');
  expect(within(panel).getByText('Остаток к разноске 9 м')).toBeTruthy();
  fireEvent.change(second, { target: { value: '9' } });
  await waitFor(() => expect((save as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(save);
  expect(await within(panel).findByText('Зачтено 21 м')).toBeTruthy();
  expect(apiClient.put).toHaveBeenLastCalledWith(path, {
    unitId: 'metre', parts: [{ assignmentId: 'aa', volume: 12 }, { assignmentId: 'bb', volume: 9 }],
  }, { headers: { 'If-Match': '2' } });
  await act(async () => {
    view = { ...view, version: '4', fact: { ...view.fact, accepted: 15, remaining: 15, state: 'stale' } };
    await client.invalidateQueries({ queryKey: ['planning'] });
  });
  expect(await within(panel).findByText('Превышение на 6 м')).toBeTruthy();
  expect((save as HTMLButtonElement).disabled).toBe(true);
  fireEvent.change(second, { target: { value: '3' } });
  fireEvent.click(save);
  expect(await within(panel).findByText('Зачтено 15 м')).toBeTruthy();
  fireEvent.click(within(panel).getByRole('button', { name: 'Вернуться к смете' }));
  expect(screen.queryByRole('region', { name: 'Разноска факта · Рамы' })).toBeNull();
});

it('при 409 сохраняет ввод и требует перечитать версию перед повтором', async () => {
  mockSave();
  vi.mocked(apiClient.put).mockImplementationOnce(async () => {
    view = { ...view, version: '2', fact: { ...view.fact, accepted: 15, remaining: 15 } };
    throw { response: { status: 409, data: { error: 'Факт изменился' } } };
  });
  mount();
  const panel = await openAllocation();
  const first = await within(panel).findByRole<HTMLInputElement>('textbox', { name: 'Факт строки 18, м' });
  const save = within(panel).getByRole<HTMLButtonElement>('button', { name: 'Сохранить разноску' });
  fireEvent.change(first, { target: { value: '12' } });
  fireEvent.click(save);
  await within(panel).findByText(/Набранные объёмы сохранены в форме/);
  expect(first.value).toBe('12');
  expect(save.disabled).toBe(true);
  fireEvent.click(within(panel).getByRole('button', { name: 'Перечитать факт' }));
  await waitFor(() => expect(save.disabled).toBe(false));
  expect(first.value).toBe('12');
  fireEvent.click(save);
  expect(await within(panel).findByText('Зачтено 12 м')).toBeTruthy();
  expect(apiClient.put).toHaveBeenLastCalledWith(path, { unitId: 'metre', parts: [{ assignmentId: 'aa', volume: 12 }] },
    { headers: { 'If-Match': '2' } });
});

it('после смены единицы строки старая разноска открывается и сохраняется в единице принятого факта', async () => {
  firstUnit = 'piece';
  view = { ...view, targets: [targets[1]], fact: { ...view.fact, state: 'stale' },
    previous: [{ assignmentId: 'aa', revisionId: revision.id, rowId: 'a', volume: 12 }] };
  mockSave();
  mount();
  const panel = await openAllocation();
  expect(screen.getByText('План 42 шт.')).toBeTruthy();
  expect(await within(panel).findByText('Принято 21 м')).toBeTruthy();
  expect(within(panel).getByText('Прежняя строка недоступна · 12 м')).toBeTruthy();
  fireEvent.change(within(panel).getByRole('textbox', { name: 'Факт строки 24, м' }), { target: { value: '5' } });
  fireEvent.click(within(panel).getByRole('button', { name: 'Сохранить разноску' }));
  expect(await within(panel).findByText('Зачтено 5 м')).toBeTruthy();
  expect(apiClient.put).toHaveBeenLastCalledWith(path, { unitId: 'metre', parts: [{ assignmentId: 'bb', volume: 5 }] },
    { headers: { 'If-Match': '1' } });
});

it('после снятия последней части исчезнувшего факта закрывается без ошибки чтения', async () => {
  view = { ...view, fact: { ...view.fact, accepted: 0, remaining: 0, state: 'stale' },
    previous: [{ assignmentId: 'aa', revisionId: revision.id, rowId: 'a', volume: 12 }] };
  vi.mocked(apiClient.put).mockImplementation(async () => { factGone = true; return { status: 204 } as never; });
  mount();
  const panel = await openAllocation();
  fireEvent.change(await within(panel).findByRole('textbox', { name: 'Факт строки 18, м' }), { target: { value: '' } });
  fireEvent.click(within(panel).getByRole('button', { name: 'Сохранить разноску' }));
  await waitFor(() => expect(screen.queryByRole('region', { name: 'Разноска факта · Рамы' })).toBeNull());
  expect(screen.queryByRole('button', { name: 'Разнести факт' })).toBeNull();
  expect(apiClient.put).toHaveBeenLastCalledWith(path, { unitId: 'metre', parts: [] }, { headers: { 'If-Match': '1' } });
});

it('дробные части проверяет с точностью четырёх знаков без ложного превышения', async () => {
  view = { ...view, fact: { ...view.fact, accepted: 0.3, remaining: 0.3 } };
  mount();
  const panel = await openAllocation();
  const first = await within(panel).findByRole('textbox', { name: 'Факт строки 18, м' });
  const second = within(panel).getByRole('textbox', { name: 'Факт строки 24, м' });
  const save = within(panel).getByRole<HTMLButtonElement>('button', { name: 'Сохранить разноску' });
  fireEvent.change(first, { target: { value: '0,10001' } });
  expect(save.disabled).toBe(true);
  fireEvent.change(first, { target: { value: '0,1' } });
  fireEvent.change(second, { target: { value: '0,2' } });
  expect(within(panel).queryByText(/Превышение/)).toBeNull();
  expect(within(panel).getByText('Остаток к разноске 0 м')).toBeTruthy();
  expect(save.disabled).toBe(false);
});

it('при скрытом факте оставляет план без нулевого выполнения и без действий', async () => {
  state = 'hidden';
  canAllocate = false;
  mount();
  await openSection();
  expect(await screen.findByText('План 42 м')).toBeTruthy();
  expect(screen.getAllByText('Факт скрыт правами')).toHaveLength(2);
  expect(screen.queryByText(/0%/)).toBeNull();
  expect(screen.queryByRole('button', { name: 'Разнести факт' })).toBeNull();
});

it('показывает сверку старой связи в режиме чтения при отсутствии права на разноску', async () => {
  canAllocate = false;
  view = { ...view, fact: { ...view.fact, state: 'missing-source' } };
  mount();
  await openSection();
  fireEvent.click(await within(screen.getByRole('row', { name: /Рамы/ }))
    .findByRole('button', { name: 'Посмотреть разноску' }));
  const panel = await screen.findByRole('region', { name: 'Разноска факта · Рамы' });
  expect(await within(panel).findByText('Требуется восстановить связь с работой графика')).toBeTruthy();
  expect(within(panel).queryByRole('textbox')).toBeNull();
  expect(within(panel).queryByRole('button', { name: 'Сохранить разноску' })).toBeNull();
});
