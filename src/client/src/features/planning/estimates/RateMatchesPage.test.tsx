// @vitest-environment jsdom
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router';
import { apiClient } from '@/shared/api/client';
import type { RateMatch, UnitFactor } from '@/shared/api/planningMatches';
import { RateMatchesPage } from './RateMatchesPage';
import { WORK_TYPES } from './matchFixtures';

vi.mock('@/shared/api/client', () => ({ apiClient: { post: vi.fn(), get: vi.fn(), put: vi.fn(), delete: vi.fn() } }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), apiError: vi.fn() }));
vi.mock('@/shared/ui/Snackbar', () => ({ useSnackbar: () => toast }));
vi.mock('@/shared/hooks/useMedia', async importOriginal => ({
  ...(await importOriginal<typeof import('@/shared/hooks/useMedia')>()), useMedia: () => true,
}));
let permissions: string[] = [];
vi.mock('@/shared/api/access', () => ({
  useCan: () => ({ permission: (code: string) => permissions.includes(code), module: () => true }),
}));

/**
 * Список запомненного (plan-09, задача 4.3, ТЗ PLAN-6.1): «перенацелить» при 409 говорит словами сервера и не
 * теряет набранного; «забыть» — с подтверждением и версией записи; без права правки — только чтение.
 */

beforeAll(() => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.releasePointerCapture ??= () => {};
  Element.prototype.scrollIntoView ??= () => {};
});

let version = '3';
let overrides: Partial<RateMatch>;
let afterRestore: boolean;
let oldArchived: boolean;
let suggestion: Partial<UnitFactor>;
const unitNames: Record<string, string> = { 'u-m': 'м', 'u-alt': 'км', 'u-sht': 'шт' };
const match = (): RateMatch => ({
  id: 'm1', version, rateCode: 'ГЭСНм08-03-591-02', normativeBase: null, workTypeId: 'w1', workTypeName: 'Прокладка кабеля до 1 кВ',
  unitId: 'u-m', unitName: 'м', factor: 100, sourceUnit: '100 м', issue: null, updatedAt: '2026-10-20T10:00:00Z', updatedBy: 'Смирнова А. В.',
  ...overrides,
});

beforeEach(() => {
  version = '3';
  overrides = {};
  afterRestore = false;
  oldArchived = false;
  suggestion = {};
  permissions = ['plan.estimate.read', 'plan.estimate.edit'];
  vi.mocked(apiClient.get).mockImplementation(async (url: string, config?: { params?: Record<string, unknown> }) => {
    if (url === '/plan/rate-matches') return { data: { items: [match()], total: 1 } } as never;
    if (url === '/plan/resource-matches') return { data: { items: [{
      id: 'legacy1', version: '4', kind: 'code', sourceText: 'ФССЦ-0090', sourceUnit: null,
      legacyStatus: 'conflict', nomenclatureId: 'n1', nomenclatureName: 'Кабель', issue: null,
      updatedAt: '2026-10-20T10:00:00Z', updatedBy: null,
    }], total: 1 } } as never;
    if (url === '/work-types') {
      if (!afterRestore) return { data: WORK_TYPES } as never;
      const [previous, current] = WORK_TYPES;
      const priorRecord = { ...previous, archived: oldArchived };
      return { data: config?.params?.forSavedReferences ? [priorRecord, current] : [current] } as never;
    }
    if (url === '/common-data/u-alt') return { data: { displayName: 'км' } } as never;
    if (url === '/work-types/groups') return { data: [] } as never;
    if (url === '/plan/unit-factor') {
      const unitId = String(config?.params?.unitId);
      return { data: { factor: 1, sourceUnit: config?.params?.sourceUnit, unitId, unit: unitNames[unitId], reason: null,
        ...suggestion } } as never;
    }
    throw new Error(`неожиданный адрес ${url}`);
  });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <QueryClientProvider client={qc}>
      <MemoryRouter><RateMatchesPage /></MemoryRouter>
    </QueryClientProvider>,
  );
}

async function rowAction(name: string) {
  fireEvent.keyDown(await screen.findByRole('button', { name: 'Действия' }), { key: 'Enter' });
  fireEvent.click(await screen.findByRole('menuitem', { name }));
}

it('показывает конфликт прежнего правила и сохраняет действующие операции списка', async () => {
  mount();
  fireEvent.click(screen.getByRole('tab', { name: 'Материалы' }));
  expect(await screen.findByText('Прежние привязки отличаются')).toBeTruthy();
  await rowAction('Забыть…');
  expect(screen.getByText('Из истории исчезнет материал «ФССЦ-0090». Привязки в редакциях сохранятся.')).toBeTruthy();
});

describe('запомненные шифры', () => {
  it('после восстановления сохраняет коэффициент с прежними UUID вида и единицы', async () => {
    afterRestore = true;
    overrides = { unitId: 'u-alt', unitName: 'км' };
    mount();
    await rowAction('Перенацелить…');

    const dialog = within(await screen.findByRole('dialog'));
    const factor = dialog.getByRole('textbox', { name: 'Коэффициент пересчёта' });
    await waitFor(() => expect(factor).toHaveProperty('disabled', false));
    expect(dialog.getByText('км')).toBeTruthy();
    const select = dialog.getByRole('combobox', { name: 'Вид работы' });
    fireEvent.keyDown(select, { key: 'Enter' });
    expect(await screen.findByRole('option', { name: '02 Монтаж электроустановочных изделий' })).toBeTruthy();
    expect(screen.getByRole('option', { name: /Прокладка кабеля до 1 кВ/ }).getAttribute('aria-disabled')).toBe('true');
    fireEvent.keyDown(screen.getByRole('listbox'), { key: 'Escape' });

    fireEvent.change(factor, { target: { value: '2' } });
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { ...match(), factor: 2 } } as never);
    fireEvent.click(dialog.getByRole('button', { name: 'Перенацелить' }));
    await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/plan/rate-matches/m1',
      { workTypeId: 'w1', unitId: 'u-alt', factor: '2' }, { headers: { 'If-Match': '3' } }));
  });

  it.each([
    { issue: 'archived', unitName: 'км', restored: false },
    { issue: 'lost', unitName: null, restored: true },
  ] as const)('берёт действующую единицу того же вида при проблеме $issue', async ({ issue, unitName, restored }) => {
    afterRestore = restored;
    overrides = { unitId: 'u-alt', unitName, issue };
    mount();
    await rowAction('Перенацелить…');

    const dialog = within(await screen.findByRole('dialog'));
    const factor = dialog.getByRole('textbox', { name: 'Коэффициент пересчёта' });
    await waitFor(() => expect(factor).toHaveProperty('disabled', false));
    expect(dialog.getByText('м')).toBeTruthy();
    expect(factor).toHaveProperty('value', '');
    fireEvent.change(factor, { target: { value: '2' } });
    vi.mocked(apiClient.put).mockResolvedValueOnce({
      data: { ...match(), unitId: 'u-m', unitName: 'м', issue: null, factor: 2 },
    } as never);
    fireEvent.click(dialog.getByRole('button', { name: 'Перенацелить' }));
    await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/plan/rate-matches/m1',
      { workTypeId: 'w1', unitId: 'u-m', factor: '2' }, { headers: { 'If-Match': '3' } }));
  });

  it.each([
    { status: 400, error: 'Единица «км» в архиве.', updated: { issue: 'archived' }, nextVersion: '3' },
    { status: 409, error: 'Запомненное сопоставление тем временем изменили.',
      updated: { unitId: 'u-m', unitName: 'м', factor: 80 }, nextVersion: '4' },
  ] as const)('после $status при смене единицы сохраняет показанный коэффициент', async ({ status, error, updated, nextVersion }) => {
    overrides = { unitId: 'u-alt', unitName: 'км' };
    mount();
    await rowAction('Перенацелить…');
    const dialog = within(await screen.findByRole('dialog'));
    const factor = dialog.getByRole('textbox', { name: 'Коэффициент пересчёта' });
    const save = dialog.getByRole('button', { name: 'Перенацелить' });
    await waitFor(() => expect(factor).toHaveProperty('disabled', false));
    expect(dialog.getByText('км')).toBeTruthy();
    fireEvent.change(factor, { target: { value: '7' } });
    vi.mocked(apiClient.put).mockImplementationOnce(async () => {
      overrides = { ...overrides, ...updated };
      version = nextVersion;
      throw { response: { status, data: { error } } };
    });
    fireEvent.click(save);
    expect((await dialog.findByRole('alert')).textContent).toContain(error);
    expect(apiClient.put).toHaveBeenCalledWith('/plan/rate-matches/m1',
      { workTypeId: 'w1', unitId: 'u-alt', factor: '7' }, { headers: { 'If-Match': '3' } });
    await dialog.findByText('м');
    expect(factor).toHaveProperty('value', '');
    await dialog.findByText(/коэффициент предложен единицами/);
    expect(factor.getAttribute('placeholder')).toBe('1');

    vi.mocked(apiClient.put).mockResolvedValueOnce({
      data: { ...match(), unitId: 'u-m', unitName: 'м', issue: null, factor: 1 },
    } as never);
    fireEvent.click(save);
    await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/plan/rate-matches/m1',
      { workTypeId: 'w1', unitId: 'u-m', suggestedForUnit: 'м' }, { headers: { 'If-Match': nextVersion } }));
  });

  it('показывает точную подсказку на верхней границе и запрашивает точный пересчёт', async () => {
    overrides = { unitId: 'u-alt', unitName: 'км', issue: 'archived' };
    suggestion = { factor: 1e12, factorExact: '999999999999.999999' };
    mount();
    await rowAction('Перенацелить…');
    const dialog = within(await screen.findByRole('dialog'));
    await dialog.findByPlaceholderText('999999999999,999999');
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: match() } as never);
    fireEvent.click(dialog.getByRole('button', { name: 'Перенацелить' }));
    await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/plan/rate-matches/m1',
      { workTypeId: 'w1', unitId: 'u-m', suggestedForUnit: 'м' }, { headers: { 'If-Match': '3' } }));
  });

  it('после переименования обновляет единицу и требует ручной коэффициент, если подсказки больше нет', async () => {
    overrides = { unitId: 'u-alt', unitName: 'км', issue: 'archived' };
    mount();
    await rowAction('Перенацелить…');
    const dialog = within(await screen.findByRole('dialog'));
    const save = dialog.getByRole('button', { name: 'Перенацелить' });
    await dialog.findByPlaceholderText('1');
    vi.mocked(apiClient.put).mockImplementationOnce(async () => {
      suggestion = { unit: 'см', factor: null, factorExact: null, reason: 'Назовите коэффициент.' };
      throw { response: { status: 409, data: { error: 'Название единицы измерения изменилось.' } } };
    });
    fireEvent.click(save);
    expect((await dialog.findByRole('alert')).textContent).toContain('Название единицы измерения изменилось.');
    expect(dialog.getByText('см')).toBeTruthy();
    expect(dialog.getByText('Назовите коэффициент.')).toBeTruthy();
    expect(save).toHaveProperty('disabled', true);
    expect(apiClient.put).toHaveBeenCalledExactlyOnceWith('/plan/rate-matches/m1',
      { workTypeId: 'w1', unitId: 'u-m', suggestedForUnit: 'м' }, { headers: { 'If-Match': '3' } });
  });

  it.each([false, true])('редактирование состава после восстановления (прежняя карточка в архиве: %s)', async archived => {
    afterRestore = true;
    oldArchived = archived;
    overrides = {
      issue: archived ? 'archived' : null,
      assignments: [
        { workTypeId: 'w1', unitId: 'u-alt', workTypeName: WORK_TYPES[0].displayName,
          unitName: 'км', isPrimary: true, mode: 'factor', factor: 100 },
        { workTypeId: 'w2', unitId: 'u-sht', workTypeName: WORK_TYPES[1].displayName,
          unitName: 'шт', isPrimary: false, mode: 'factor', factor: 3 },
      ],
    };
    mount();
    await rowAction('Перенацелить…');

    const dialog = within(await screen.findByRole('dialog'));
    const [factor] = dialog.getAllByRole('textbox', { name: 'Коэффициент пересчёта' });
    const save = dialog.getByRole('button', { name: 'Перенацелить' });
    if (archived) {
      await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith('/work-types',
        { params: { purpose: 'display', forSavedReferences: true } }));
      expect(factor).toHaveProperty('disabled', true);
      expect(save).toHaveProperty('disabled', true);
      return;
    }

    await waitFor(() => expect(factor).toHaveProperty('disabled', false));
    fireEvent.change(factor, { target: { value: '2' } });
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: match() } as never);
    fireEvent.click(save);
    await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/plan/rate-matches/m1', { assignments: [
      { workTypeId: 'w1', unitId: 'u-alt', isPrimary: true, mode: 'factor', factor: 2 },
      { workTypeId: 'w2', unitId: 'u-sht', isPrimary: false, mode: 'factor', factor: 3 },
    ] }, { headers: { 'If-Match': '3' } }));
  });

  it('перенацелить: 409 — причина словами сервера, окно открыто с выбором; повтор — по перечитанной версии', async () => {
    mount();
    expect(await screen.findByText('ГЭСНм08-03-591-02')).toBeTruthy();
    await rowAction('Перенацелить…');

    const dialog = await screen.findByRole('dialog');
    const select = within(dialog).getByRole('combobox', { name: 'Вид работы' });
    await waitFor(() => expect(select.textContent).toContain('Прокладка кабеля до 1 кВ'));
    fireEvent.keyDown(select, { key: 'Enter' });
    fireEvent.click(await screen.findByRole('option', { name: '02 Монтаж электроустановочных изделий' }));
    // Другой вид работы — коэффициент снова предлагает сервер; до ответа перенацеливать нечем.
    await within(dialog).findByText(/коэффициент предложен единицами/);
    const factor = within(dialog).getByRole('textbox', { name: 'Коэффициент пересчёта' });
    fireEvent.change(factor, { target: { value: '7' } });

    vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: {
      error: 'Запомненное сопоставление тем временем изменили — перечитайте список запомненного и повторите.',
    } } });
    version = '4';
    fireEvent.click(within(dialog).getByRole('button', { name: 'Перенацелить' }));

    expect((await within(dialog).findByRole('alert')).textContent).toMatch(/тем временем изменили — перечитайте/);
    expect(apiClient.put).toHaveBeenCalledWith('/plan/rate-matches/m1', { workTypeId: 'w2', unitId: 'u-sht', factor: '7' },
      { headers: { 'If-Match': '3' } });
    expect(within(dialog).getByRole('combobox', { name: 'Вид работы' }).textContent).toContain('Монтаж электроустановочных изделий');

    // Список перечитан — повтор называет новую версию записи.
    await waitFor(() => expect(vi.mocked(apiClient.get).mock.calls.filter(([u]) => u === '/plan/rate-matches').length).toBeGreaterThan(1));
    expect(factor).toHaveProperty('value', '7');
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { ...match(), workTypeId: 'w2', workTypeName: 'Монтаж электроустановочных изделий' } } as never);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Перенацелить' }));
    await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/plan/rate-matches/m1',
      { workTypeId: 'w2', unitId: 'u-sht', factor: '7' }, { headers: { 'If-Match': '4' } }));
  });

  it('забыть — с подтверждением и версией записи', async () => {
    mount();
    await rowAction('Забыть…');
    expect(await screen.findByText(/перестанут подставлять шифр «ГЭСНм08-03-591-02»/)).toBeTruthy();
    expect(apiClient.delete).not.toHaveBeenCalled();
    vi.mocked(apiClient.delete).mockResolvedValueOnce({} as never);
    fireEvent.click(screen.getByRole('button', { name: 'Забыть' }));
    await waitFor(() => expect(apiClient.delete).toHaveBeenCalledWith('/plan/rate-matches/m1', { headers: { 'If-Match': '3' } }));
  });

  it('без права правки — список читается, действий нет', async () => {
    permissions = ['plan.estimate.read'];
    mount();
    expect(await screen.findByText('ГЭСНм08-03-591-02')).toBeTruthy();
    expect(screen.getByText('100 м → м × 100')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Действия' })).toBeNull();
  });
});
