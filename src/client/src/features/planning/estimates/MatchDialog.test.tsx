// @vitest-environment jsdom
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiClient } from '@/shared/api/client';
import type { RateMatch } from '@/shared/api/planningMatches';
import { MatchDialog, type MatchTarget } from './MatchDialog';
import { PointRateDialog } from './PointMatchDialogs';
import { REVISION, ROWS, SECTIONS, WORK_TYPES } from './matchFixtures';

vi.mock('@/shared/api/client', () => ({ apiClient: { post: vi.fn(), get: vi.fn(), put: vi.fn(), delete: vi.fn() } }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), apiError: vi.fn() }));
vi.mock('@/shared/ui/Snackbar', () => ({ useSnackbar: () => toast }));
let permissions: string[] = [];
vi.mock('@/shared/api/access', () => ({
  useCan: () => ({ permission: (code: string) => permissions.includes(code), module: () => true }),
}));

/**
 * Окно сопоставления строк (plan-09, задача 4.1, ТЗ PLAN-6.1, CORE-8): раздел целиком одной единицей, коэффициент с
 * обеими единицами, «запомнено» с отменой, «новый вид работы» только при праве, отказ 409 — без потери набранного.
 */

beforeAll(() => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.releasePointerCapture ??= () => {};
  Element.prototype.scrollIntoView ??= () => {};
});

beforeEach(() => {
  permissions = ['plan.estimate.edit'];
  vi.mocked(apiClient.get).mockImplementation(async (url: string, config?: { params?: Record<string, unknown> }) => {
    if (url === '/work-types/groups') return { data: [
      { id: 'outside', name: 'Кабели', parentId: 'external', path: ['Наружные сети', 'Кабели'], version: 'g1' },
      { id: 'inside', name: 'Кабели', parentId: 'internal', path: ['Внутренние сети', 'Кабели'], version: 'g2' },
    ] } as never;
    if (url === '/work-types') return {
      data: config?.params?.groupId === 'inside' ? [WORK_TYPES[1]] : config?.params?.ungrouped ? [WORK_TYPES[0]] : WORK_TYPES,
    } as never;
    if (url.startsWith('/common-data/u-')) return { data: { displayName: url.endsWith('u-sht') ? 'шт' : 'м' } } as never;
    if (url === '/plan/unit-factor') {
      const unitId = config?.params?.unitId;
      return { data: { factor: 100, sourceUnit: config?.params?.sourceUnit, unitId, unit: unitId === 'u-sht' ? 'шт' : 'м', reason: null } } as never;
    }
    throw new Error(`неожиданный адрес ${url}`);
  });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount(target: MatchTarget, onClose = vi.fn(),
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {
  render(
    <QueryClientProvider client={qc}>
      <MatchDialog revision={REVISION} rows={ROWS} sections={SECTIONS} target={target} onClose={onClose} />
    </QueryClientProvider>,
  );
  return onClose;
}

/** Выбрать вид работы и дождаться коэффициента сервера: до него сопоставлять нечем. */
async function pickWorkType(name: string) {
  const select = await screen.findByRole('combobox', { name: 'Вид работы' });
  await waitFor(() => expect(select.hasAttribute('disabled')).toBe(false));
  fireEvent.keyDown(select, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name }));
  await screen.findByText(/коэффициент предложен единицами/);
}

describe('сопоставление раздела ЛСР', () => {
  it('в выборе вида работы числовой шифр отображается с точностью ответа сервера', async () => {
    const codeText = '9007199254740993';
    const choice = {
      ...WORK_TYPES[1],
      workTypeFields: { code: 'Шифр', name: null, unit: 'ЕдиницаИзмерения', codeText },
      data: { ...WORK_TYPES[1].data, Шифр: Number(codeText) },
    };
    const get = vi.mocked(apiClient.get).getMockImplementation()!;
    vi.mocked(apiClient.get).mockImplementation((url, config) => (
      url === '/work-types' ? Promise.resolve({ data: [choice] } as never) : get(url, config)
    ));
    mount({ kind: 'section', code: '9' });
    await pickWorkType(`${codeText} ${choice.displayName}`);
  });

  it('клавиатура открывает отбор по полному пути или список видов без группы', async () => {
    mount({ kind: 'section', code: '9' });
    const groups = await screen.findByRole('combobox', { name: 'Группа видов работ' });
    fireEvent.keyDown(groups, { key: 'Enter' });
    expect(await screen.findByRole('option', { name: 'Наружные сети / Кабели' })).toBeTruthy();
    fireEvent.click(await screen.findByRole('option', { name: 'Внутренние сети / Кабели' }));
    await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith('/work-types', {
      params: { purpose: 'choice', groupId: 'inside' },
    }));
    await pickWorkType('02 Монтаж электроустановочных изделий');

    fireEvent.keyDown(groups, { key: 'Enter' });
    fireEvent.click(await screen.findByRole('option', { name: 'Без группы' }));
    await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith('/work-types', {
      params: { purpose: 'choice', ungrouped: true },
    }));
    expect(screen.getByRole('combobox', { name: 'Вид работы' }).textContent).toContain('Монтаж электроустановочных изделий');
  });

  it('раздел целиком: строки выбранной единицы, коэффициент сервера с примером; другие единицы ждут', async () => {
    const onClose = mount({ kind: 'section', code: '9' });
    await pickWorkType('02 Монтаж электроустановочных изделий');

    expect(await screen.findByText(/например, 9\.4: 2,16 × 100 =/)).toBeTruthy();
    expect(screen.getByText('другая единица — останется ждать')).toBeTruthy();

    vi.mocked(apiClient.post).mockResolvedValueOnce({ data: {
      matched: 2, skipped: [], version: '6', units: { sourceUnit: '100 шт', unit: 'шт', factor: 100 },
      memory: { remembered: 2, replaced: 0, failed: false },
    } } as never);
    fireEvent.click(screen.getByRole('button', { name: 'Сопоставить 2 строки' }));

    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(apiClient.post).toHaveBeenCalledWith('/plan/revisions/rev3/lines/match', expect.objectContaining({
      lineIds: ['r1', 'r2'], workTypeId: 'w2', unitId: 'u-sht', sourceUnit: '100 шт', remember: true,
    }), { headers: { 'If-Match': '5' } });
    expect(toast.success).toHaveBeenCalledWith(expect.stringMatching(/Сопоставлено: 2 строки .* · запомнено/));
  });

  it('«и к следующему»: окно переходит к следующему разделу, где ждут, и правит по новой версии', async () => {
    mount({ kind: 'section', code: '9' });
    await pickWorkType('02 Монтаж электроустановочных изделий');
    vi.mocked(apiClient.post).mockResolvedValueOnce({ data: {
      matched: 2, skipped: [], version: '6', units: { sourceUnit: '100 шт', unit: 'шт', factor: 100 },
      memory: { remembered: 0, replaced: 0, failed: false },
    } } as never);
    fireEvent.click(await screen.findByRole('button', { name: 'Сопоставить и к следующему' }));

    expect(await screen.findByRole('heading', { name: 'Сопоставить раздел 10' })).toBeTruthy();
    await pickWorkType('02 Монтаж электроустановочных изделий');
    vi.mocked(apiClient.post).mockResolvedValueOnce({ data: {
      matched: 1, skipped: [], version: '7', units: { sourceUnit: '100 шт', unit: 'шт', factor: 100 },
      memory: { remembered: 0, replaced: 0, failed: false },
    } } as never);
    fireEvent.click(await screen.findByRole('button', { name: 'Сопоставить 1 строку' }));
    await waitFor(() => expect(apiClient.post).toHaveBeenLastCalledWith('/plan/revisions/rev3/lines/match',
      expect.objectContaining({ lineIds: ['r6'] }), { headers: { 'If-Match': '6' } }));
  });

  it('409: причина словами сервера, окно открыто, выбор цел', async () => {
    const onClose = mount({ kind: 'section', code: '9' });
    await pickWorkType('02 Монтаж электроустановочных изделий');
    vi.mocked(apiClient.post).mockRejectedValueOnce({
      response: { status: 409, data: { error: 'Редакцию тем временем изменили — перечитайте её и повторите.' } },
    });
    fireEvent.click(await screen.findByRole('button', { name: 'Сопоставить 2 строки' }));

    expect((await screen.findByRole('alert')).textContent).toMatch(/тем временем изменили — перечитайте/);
    expect(onClose).not.toHaveBeenCalled();
    expect(screen.getByRole('combobox', { name: 'Вид работы' }).textContent).toContain('Монтаж электроустановочных изделий');
    expect(screen.getByRole('button', { name: 'Сопоставить 2 строки' }).hasAttribute('disabled')).toBe(false);
  });

  it('другая единица раздела — набранный коэффициент сброшен: он был для прежней', async () => {
    mount({ kind: 'section', code: '9' });
    await pickWorkType('02 Монтаж электроустановочных изделий');
    const factor = screen.getByRole('textbox', { name: 'Коэффициент пересчёта' }) as HTMLInputElement;
    fireEvent.change(factor, { target: { value: '100' } });
    expect(factor.value).toBe('100');

    fireEvent.click(screen.getByRole('button', { name: /^100 м/ }));
    expect((screen.getByRole('textbox', { name: 'Коэффициент пересчёта' }) as HTMLInputElement).value).toBe('');
  });
});

describe('новый вид работы — только с правом на классификатор', () => {
  it('без core.worktypes.edit действия нет в разметке', async () => {
    mount({ kind: 'section', code: '9' });
    await screen.findByRole('combobox', { name: 'Вид работы' });
    expect(screen.queryByRole('button', { name: 'Новый вид работы' })).toBeNull();
  });

  it('с правом — шаг окна, заведённый вид сразу выбран', async () => {
    permissions = ['plan.estimate.edit', 'core.worktypes.edit'];
    const newWork = {
      id: 'w3', displayName: '03 Монтаж розеток', workTypeFields: { code: 'Шифр', name: 'Работа', unit: 'Ед' },
      data: { Шифр: '03', Работа: 'Монтаж розеток', Ед: { entryId: 'u-sht', displayName: 'шт' } },
    };
    let created = false;
    vi.mocked(apiClient.get).mockImplementation(async (url: string, config) => {
      if (url === '/work-types') return { data: created ? [...WORK_TYPES, newWork] : WORK_TYPES } as never;
      if (url === '/work-types/groups') return { data: [] } as never;
      if (url === '/document-types') return { data: [
        { id: 't-unit', code: 'ЕдиницаИзмерения' },
        { id: 't-work', ownDoorCode: 'ВидРаботы', ownDoorRootId: 't-work', ownDoorPreferredRootId: 't-work',
          workTypeUnitTypeId: 't-legacy', workTypeUnitChoiceTypeIds: ['t-legacy', 't-legacy-child'] },
      ] } as never;
      if (url === '/common-data') return { data: config?.params?.typeId === 't-legacy-child'
        ? [{ id: 'u-sht', displayName: 'шт' }] : [{ id: 'u-m', displayName: 'м' }] } as never;
      if (url === '/plan/unit-factor') return { data: { factor: 100, sourceUnit: '100 шт', unitId: 'u-sht', unit: 'шт', reason: null } } as never;
      throw new Error(`неожиданный адрес ${url}`);
    });
    mount({ kind: 'section', code: '9' });
    fireEvent.click(await screen.findByRole('button', { name: 'Новый вид работы' }));
    fireEvent.change(await screen.findByLabelText(/^Код/), { target: { value: '03' } });
    fireEvent.change(screen.getByLabelText(/^Наименование/), { target: { value: 'Монтаж розеток' } });
    // Единица предложена по единице расценки: «100 шт» → «шт».
    await waitFor(() => expect(screen.getByRole('combobox', { name: /Единица измерения/ }).textContent).toContain('шт'));

    vi.mocked(apiClient.post).mockImplementationOnce(async () => {
      created = true;
      return { data: newWork } as never;
    });
    fireEvent.click(screen.getByRole('button', { name: 'Завести и выбрать' }));

    await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/work-types', expect.objectContaining({
      displayName: '03 Монтаж розеток',
      workType: { code: '03', name: 'Монтаж розеток', unitId: 'u-sht', unitName: 'шт',
        workTypeId: 't-work', unitTypeId: 't-legacy' },
    })));
    expect(apiClient.get).toHaveBeenCalledWith('/common-data', expect.objectContaining({
      params: { purpose: 'choice', scope: 'System', typeId: 't-legacy-child' },
    }));
    expect(apiClient.get).not.toHaveBeenCalledWith('/common-data', { params: expect.objectContaining({ typeId: 't-unit' }) });
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Вид работы' }).textContent).toContain('Монтаж розеток'));
  });

  it.each([false, true])('после смены цели перечитывает кэш единиц и сохраняет поля при первом отказе %s', async failsOnce => {
    permissions = ['plan.estimate.edit', 'core.worktypes.edit'];
    let target = 't-before';
    let newReads = 0;
    let available = !failsOnce;
    vi.mocked(apiClient.get).mockImplementation(async (url: string, config) => {
      if (url === '/work-types') return { data: WORK_TYPES } as never;
      if (url === '/work-types/groups') return { data: [] } as never;
      if (url === '/document-types') return { data: [
        { id: 't-work', ownDoorCode: 'ВидРаботы', ownDoorRootId: 't-work', ownDoorPreferredRootId: 't-work',
          workTypeUnitTypeId: target, workTypeUnitChoiceTypeIds: [target] },
      ] } as never;
      if (url === '/common-data') {
        if (config?.params?.typeId === 't-before') return { data: [{ id: 'u-sht', displayName: 'шт' }] } as never;
        newReads += 1;
        if (!available) {
          throw { response: { status: 503, data: { error: 'Чтение единиц временно недоступно.' } } };
        }
        return { data: [{ id: 'u-m', displayName: 'м' }] } as never;
      }
      if (url === '/plan/unit-factor') return { data: { factor: 1, unit: 'м', reason: null } } as never;
      throw new Error(`неожиданный адрес ${url}`);
    });
    vi.mocked(apiClient.post).mockImplementationOnce(async () => {
      target = 't-after';
      throw { response: { status: 409, data: { code: 'unit-target-changed', error: 'Выберите единицу заново.' } } };
    }).mockResolvedValueOnce({ data: WORK_TYPES[0] } as never);
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    qc.setQueryData(['planning', 'unit-choices', 't-after', ['t-after']], [{ id: 'u-archived', name: 'архивная' }]);
    mount({ kind: 'section', code: '9' }, vi.fn(), qc);
    fireEvent.click(await screen.findByRole('button', { name: 'Новый вид работы' }));
    const code = await screen.findByLabelText<HTMLInputElement>(/^Код/);
    const name = screen.getByLabelText<HTMLInputElement>(/^Наименование/);
    fireEvent.change(code, { target: { value: '03' } });
    fireEvent.change(name, { target: { value: 'Монтаж розеток' } });
    const submit = screen.getByRole('button', { name: 'Завести и выбрать' });
    await waitFor(() => expect(submit.hasAttribute('disabled')).toBe(false));
    fireEvent.click(submit);
    await screen.findByText('Выберите единицу заново.');
    await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith('/common-data', expect.objectContaining({
      params: expect.objectContaining({ typeId: 't-after' }),
    })));
    expect(code.value).toBe('03');
    expect(name.value).toBe('Монтаж розеток');
    expect(submit.hasAttribute('disabled')).toBe(true);
    let readsBeforeRetry = 0;
    if (failsOnce) {
      expect(await screen.findByText('Чтение единиц временно недоступно.')).toBeTruthy();
      readsBeforeRetry = newReads;
      available = true;
      fireEvent.click(await screen.findByRole('button', { name: 'Повторить чтение' }));
    }
    const select = await screen.findByRole('combobox', { name: 'Единица измерения' });
    await waitFor(() => expect(select.hasAttribute('disabled')).toBe(false));
    fireEvent.keyDown(select, { key: 'Enter' });
    const live = await screen.findByRole('option', { name: 'м' });
    expect(screen.queryByRole('option', { name: 'архивная' })).toBeNull();
    fireEvent.click(live);
    expect(submit.hasAttribute('disabled')).toBe(false);
    expect(newReads).toBe(readsBeforeRetry + 1);
    fireEvent.click(submit);
    await waitFor(() => expect(apiClient.post).toHaveBeenLastCalledWith('/work-types', expect.objectContaining({
      workType: { code: '03', name: 'Монтаж розеток', unitId: 'u-m', unitName: 'м', workTypeId: 't-work', unitTypeId: 't-after' },
    })));
  });
});

describe('классификатор не заведён — состояние, а не «пусто» [WORK-59] [CORE-20.4]', () => {
  const MISSING = 'Классификатор видов работ ещё не заведён: нет справочника единиц измерения.';

  beforeEach(() => {
    permissions = ['plan.estimate.edit', 'core.worktypes.edit'];
    vi.mocked(apiClient.get).mockImplementation(async (url: string) => {
      if (url === '/work-types') {
        throw { response: { status: 409, data: { code: 'directory-missing', reason: 'unit-missing', error: MISSING } } };
      }
      throw new Error(`неожиданный адрес ${url}`);
    });
  });

  it.each([
    ['раздел', { kind: 'section', code: '9' } as MatchTarget],
    ['строка', { kind: 'row', rowId: 'r4' } as MatchTarget],
  ])('%s: слова отказа подсказкой поля, без «Классификатор пуст» и без «Новый вид работы» даже с правом', async (_, target) => {
    mount(target);
    expect(await screen.findByText(MISSING)).toBeTruthy();
    expect(screen.getByRole('combobox', { name: 'Вид работы' }).hasAttribute('disabled')).toBe(true);
    expect(screen.queryByText('Классификатор пуст')).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Новый вид работы' })).toBeNull();
  });
});

describe('построчное сопоставление', () => {
  function preview(volume: string | null = '0') {
    vi.mocked(apiClient.post).mockResolvedValueOnce({ data: {
      version: '5', previewFingerprint: 'verified-result',
      assignments: [{ workTypeId: 'w1', workTypeName: WORK_TYPES[0].displayName,
        unitId: 'u-m', unit: 'м', mode: 'explicit', isPrimary: true, factor: null, volume,
        reason: volume === null ? 'В смете не указан исходный объём.' : null }],
    } } as never);
  }

  function restoreExactRoot(saved: 'active' | 'archived' | 'missing') {
    const previous = {
      ...WORK_TYPES[0], archived: saved === 'archived',
      workTypeFields: { code: 'Код', name: null, unit: 'УнаследованнаяЕдиница' },
      data: { Код: '01', УнаследованнаяЕдиница: WORK_TYPES[0].data.ЕдиницаИзмерения },
    };
    const get = vi.mocked(apiClient.get).getMockImplementation()!;
    vi.mocked(apiClient.get).mockImplementation((url, config) => {
      if (url !== '/work-types') return get(url, config);
      const data = config?.params?.forSavedReferences && saved !== 'missing'
        ? [previous, WORK_TYPES[1]] : [WORK_TYPES[1]];
      return Promise.resolve({ data } as never);
    });
  }

  it('сохраняет коэффициент прежнего вида работ и предлагает для замены только точный корень', async () => {
    restoreExactRoot('active');
    vi.mocked(apiClient.post).mockReset();
    preview('1240');
    const onClose = mount({ kind: 'row', rowId: 'r4' });
    const factor = await screen.findByRole('textbox', { name: 'Коэффициент' });
    await waitFor(() => expect(factor.hasAttribute('disabled')).toBe(false));

    const select = screen.getByRole('combobox', { name: 'Заменить вид работы' });
    fireEvent.keyDown(select, { key: 'Enter' });
    const exact = await screen.findByRole('option', { name: WORK_TYPES[1].displayName });
    expect(screen.queryByRole('option', { name: WORK_TYPES[0].displayName })).toBeNull();
    fireEvent.keyDown(exact, { key: 'Escape' });
    await waitFor(() => expect(screen.queryByRole('listbox')).toBeNull());

    const save = screen.getByRole('button', { name: 'Сопоставить' });
    await waitFor(() => expect(save.hasAttribute('disabled')).toBe(false));
    preview('24.8');
    fireEvent.change(factor, { target: { value: '2' } });
    await waitFor(() => expect(apiClient.post).toHaveBeenLastCalledWith('/plan/revisions/rev3/lines/r4/match-preview',
      JSON.stringify({ workTypeId: 'w1', unitId: 'u-m', factor: '2' }), expect.anything()));
    await waitFor(() => expect(save.hasAttribute('disabled')).toBe(false));
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: {
      row: { ...ROWS[3], factor: 2 }, version: '6', units: { unit: 'м' },
      memory: { remembered: 0, replaced: 0, failed: false },
    } } as never);
    fireEvent.click(save);
    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(apiClient.put).toHaveBeenCalledWith('/plan/revisions/rev3/lines/r4/match', {
      workTypeId: 'w1', unitId: 'u-m', factor: '2', remember: true, previewFingerprint: 'verified-result',
    }, { headers: { 'If-Match': '5' } });
  });

  it.each(['archived', 'missing'] as const)('не подтверждает недоступный прежний вид (%s)', async saved => {
    restoreExactRoot(saved);
    mount({ kind: 'row', rowId: 'r4' });
    expect(await screen.findByText('Проверьте доступность выбранного вида и его единицы.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Сопоставить' }).hasAttribute('disabled')).toBe(true);
    expect(apiClient.post).not.toHaveBeenCalled();
  });

  it('просит подтверждение при выходе после правки назначения', async () => {
    const onClose = mount({ kind: 'row', rowId: 'r4' });
    const factor = await screen.findByRole('textbox', { name: 'Коэффициент' });
    await waitFor(() => expect(factor.hasAttribute('disabled')).toBe(false));
    fireEvent.change(factor, { target: { value: '120' } });
    fireEvent.click(screen.getByRole('button', { name: 'Отмена' }));
    expect(await screen.findByText('Закрыть без сохранения?')).toBeTruthy();
    expect(onClose).not.toHaveBeenCalled();
  });

  it('записывает только проверенный итог двух видов, включая точный явный объём и новую основную роль', async () => {
    const onClose = mount({ kind: 'row', rowId: 'r1' });
    async function selectWork(name: string) {
      const field = await screen.findByRole('combobox', { name: 'Вид работы' });
      await waitFor(() => expect(field.hasAttribute('disabled')).toBe(false));
      fireEvent.keyDown(field, { key: 'Enter' });
      fireEvent.click(await screen.findByRole('option', { name }));
    }
    await selectWork('Монтаж электроустановочных изделий');
    fireEvent.click(screen.getByRole('button', { name: 'Добавить назначение' }));
    await selectWork('Прокладка кабеля до 1 кВ');
    fireEvent.click(screen.getByRole('button', { name: /Сделать основным — Прокладка кабеля/ }));
    fireEvent.keyDown(screen.getByRole('button', { name: 'Способ расчёта: Коэффициент' }), { key: 'Enter' });
    fireEvent.click(await screen.findByRole('menuitemradio', { name: 'Ввести количество' }));
    const save = screen.getByRole('button', { name: 'Сопоставить' });
    expect(save.hasAttribute('disabled')).toBe(true);
    preview('999999999999.999999');
    fireEvent.change(screen.getByRole('textbox', { name: 'Количество', description: 'м' }), { target: { value: '999999999999,999999' } });
    await waitFor(() => expect(save.hasAttribute('disabled')).toBe(false));
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: {
      row: ROWS[0], version: '6', units: { sourceUnit: '100 шт', unit: 'м', factor: null },
      memory: { remembered: 0, replaced: 0, failed: true },
    } } as never);
    fireEvent.click(save);
    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(apiClient.put).toHaveBeenCalledWith('/plan/revisions/rev3/lines/r1/match', {
      assignments: [
        { workTypeId: 'w2', unitId: 'u-sht', isPrimary: false, mode: 'factor', factor: undefined },
        { workTypeId: 'w1', unitId: 'u-m', isPrimary: true, mode: 'explicit', volume: '999999999999.999999' },
      ],
      remember: true,
      previewFingerprint: 'verified-result',
    }, { headers: { 'If-Match': '5' } });
    expect(toast.success).toHaveBeenCalledWith(expect.stringContaining('запомнить не удалось'));
  });

  it('показывает итог только последнего черновика при запоздалом ответе', async () => {
    vi.mocked(apiClient.post).mockReset();
    let finishOld: (result: unknown) => void = () => {};
    vi.mocked(apiClient.post).mockImplementationOnce(() => new Promise(resolve => {
      finishOld = resolve as (result: unknown) => void;
    }));
    mount({ kind: 'row', rowId: 'r4' });
    await waitFor(() => expect(apiClient.post).toHaveBeenCalledTimes(1));
    preview('42');
    fireEvent.change(screen.getByRole('textbox', { name: 'Коэффициент' }), { target: { value: '2' } });
    const result = screen.getByRole('region', { name: 'Итог сопоставления' });
    await waitFor(() => expect(result.textContent).toContain('42 м'));
    finishOld({ data: {
      version: '5', previewFingerprint: 'stale',
      assignments: [{ workTypeId: 'w1', workTypeName: WORK_TYPES[0].displayName, unit: 'м', volume: '12' }],
    } });
    await waitFor(() => expect(result.textContent).toContain('42 м'));
    expect(result.textContent).not.toContain('12 м');
  });

  it('при конфликте сохраняет коэффициент, обновляет итог и ждёт повторного подтверждения', async () => {
    vi.mocked(apiClient.post).mockReset();
    preview();
    const onClose = mount({ kind: 'row', rowId: 'r4' });
    const save = screen.getByRole('button', { name: 'Сопоставить' });
    await waitFor(() => expect(save.hasAttribute('disabled')).toBe(false));
    vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: { error: 'Справочник изменился.' } } });
    fireEvent.click(save);
    const refresh = await screen.findByRole('button', { name: 'Перечитать и проверить' });
    expect(save.hasAttribute('disabled')).toBe(true);
    const factor = screen.getByRole('textbox', { name: 'Коэффициент' }) as HTMLInputElement;
    expect(factor.value).toBe('100');
    preview(null);
    fireEvent.click(refresh);
    await waitFor(() => expect(save.hasAttribute('disabled')).toBe(false));
    expect(factor.value).toBe('100');
    expect(apiClient.put).toHaveBeenCalledTimes(1);
    expect(onClose).not.toHaveBeenCalled();
    expect(screen.getByRole('region', { name: 'Итог сопоставления' }).textContent).toContain('В смете не указан исходный объём.');
    expect(screen.getByRole('region', { name: 'Сохранённое сопоставление' }).textContent).toContain('основной');
  });

  it('перечитывает справочник и позволяет вернуть единицу вида без сброса коэффициента', async () => {
    vi.mocked(apiClient.post).mockReset();
    const archived = { response: { status: 400, data: {
      error: 'Альтернативная единица в архиве.', workTypeId: 'w1', catalogChanged: true,
    } } };
    vi.mocked(apiClient.post).mockRejectedValueOnce(archived).mockRejectedValueOnce(archived);
    const previous = ROWS[3].unitId;
    ROWS[3].unitId = 'u-archived';
    try {
      mount({ kind: 'row', rowId: 'r4' });
      const refresh = await screen.findByRole('button', { name: 'Перечитать справочник' });
      fireEvent.click(refresh);
      await waitFor(() => expect(apiClient.post).toHaveBeenCalledTimes(2));
      const restore = await screen.findByRole('button', { name: 'Использовать единицу вида «м»' });
      preview('1240');
      fireEvent.click(restore);
      await waitFor(() => expect(apiClient.post).toHaveBeenCalledTimes(3));
      const payload = JSON.parse(vi.mocked(apiClient.post).mock.calls[2][1] as string);
      expect(payload).toEqual({ workTypeId: 'w1', unitId: 'u-m', factor: '100' });
      expect((screen.getByRole('textbox', { name: 'Коэффициент' }) as HTMLInputElement).value).toBe('100');
    } finally { ROWS[3].unitId = previous; }
  });

  it('«Отменить подстановку» снимает сопоставление строки — она снова ждёт', async () => {
    const onClose = mount({ kind: 'row', rowId: 'r4' });
    expect(await screen.findByText('Подставлено из шаблона')).toBeTruthy();
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: {
      row: { ...ROWS[3], workTypeId: null, marks: [{ code: 'unmatched', text: 'Не сопоставлена' }] }, version: '6',
      units: { sourceUnit: '100 м', unit: null, factor: null }, memory: { remembered: 0, replaced: 0, failed: false },
    } } as never);
    fireEvent.click(screen.getByRole('button', { name: 'Отменить подстановку' }));

    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(apiClient.put).toHaveBeenCalledWith('/plan/revisions/rev3/lines/r4/match', { clear: true }, { headers: { 'If-Match': '5' } });
    expect(toast.success).toHaveBeenCalledWith('Строка 9.1 снова ждёт сопоставления');
  });

  it('открывает сохранённый коэффициент из точного поля и показывает полное название', async () => {
    ROWS[3].factorExact = '999999999999.123456';
    try {
      mount({ kind: 'row', rowId: 'r4' });
      expect(await screen.findByRole('heading', { name: WORK_TYPES[0].displayName })).toBeTruthy();
      expect((screen.getByRole('textbox', { name: 'Коэффициент' }) as HTMLInputElement).value).toBe('999999999999,123456');
    } finally { delete ROWS[3].factorExact; }
  });
});

it('показывает единицы коэффициента без исходного объёма и защищает смену основного вида в шаблоне', async () => {
  const template: RateMatch = {
    id: 'template', version: '1', rateCode: 'Шифр', normativeBase: null, factor: 100, sourceUnit: '100 м',
    workTypeId: 'w1', workTypeName: WORK_TYPES[0].displayName, unitId: 'u-m', unitName: 'м',
    issue: null, updatedAt: '2026-12-01', updatedBy: null,
    assignments: [
      { workTypeId: 'w1', workTypeName: WORK_TYPES[0].displayName, unitId: 'u-m', unitName: 'м',
        isPrimary: true, mode: 'factor', factor: 100 },
      { workTypeId: 'w2', workTypeName: WORK_TYPES[1].displayName, unitId: 'u-sht', unitName: 'шт',
        isPrimary: false, mode: 'factor', factor: 2 },
    ],
  };
  const onClose = vi.fn();
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={qc}><PointRateDialog item={template} onClose={onClose} /></QueryClientProvider>);
  expect(await screen.findByText('100 м → м')).toBeTruthy();
  expect(screen.getByText('100 м → шт')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: /Сделать основным — Монтаж/ }));
  fireEvent.click(screen.getByRole('button', { name: 'Отмена' }));
  expect(await screen.findByText('Закрыть без сохранения?')).toBeTruthy();
  expect(onClose).not.toHaveBeenCalled();
});
