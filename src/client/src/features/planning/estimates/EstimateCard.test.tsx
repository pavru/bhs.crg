// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router';
import { apiClient } from '@/shared/api/client';
import type { EstimateAttachment } from '@/shared/api/planningConjuncture';
import type { Estimate, EstimateRow, HiddenPart } from '@/shared/api/planningEstimates';
import { NavigationGuardProvider } from '@/shared/ui/NavigationGuardProvider';
import { EstimateCard } from './EstimateCard';

vi.mock('@/shared/api/client', () => ({ apiClient: { post: vi.fn(), get: vi.fn(), put: vi.fn(), delete: vi.fn() } }));
let permissions: string[] = [];
vi.mock('@/shared/api/access', () => ({
  useCan: () => ({ permission: (code: string) => permissions.includes(code), module: () => true }),
}));
vi.mock('@/shared/ui/Snackbar', () => ({ useSnackbar: () => ({ success: vi.fn(), error: vi.fn(), apiError: vi.fn() }) }));

/**
 * Карточка сметы (plan-09, задача 2.3, ТЗ PLAN-5.2, PLAN-2): без `plan.estimate.cost` колонки стоимости стоят в
 * состоянии «нет права» с именем права из каталога, и ни одной суммы на экране нет.
 */

const HIDDEN: HiddenPart[] = [{ code: 'cost', permission: 'plan.estimate.cost', name: 'видеть себестоимость сметы: стоимость строк, итоги, расценки' }];
const TOTAL = 412806;

function estimate(cost: boolean, materialsUnmatched = 0): Estimate {
  return {
    id: 'e1', constructionId: 'c1', sectionId: null, name: 'ЭОМ корпус 2', kind: 'main', version: '7',
    currentRevisionId: 'r1', currentRevisionNumber: 1,
    revisions: [
      {
        id: 'r1', number: 1, current: true, importedAt: '2026-10-20T00:00:00Z', importedBy: 'Смирнова А. В.',
        sourceFileName: 'ЛСР.gsfx', schemaVersion: null, rows: 1, unmatched: 1, materialsUnmatched, unitChanged: 0,
        importId: null, partial: null, frozen: null, version: '3',
        distribution: { rows: 1, distributed: 0, partial: 0, whole: 0, undistributed: 1, carryOverPending: 0, changedAt: null }, ...(cost ? { cost: { total: TOTAL } } : {}),
      },
    ],
    ...(cost ? {} : { hidden: HIDDEN }),
  };
}

function line(cost: boolean, over: Partial<EstimateRow> = {}): EstimateRow {
  return {
    id: 'l1', order: 1, lsrSection: { code: '9', name: 'Групповые сети' }, numberInSection: '1', number: '9.4',
    subordinate: false, kind: 'work', rateCode: 'ГЭСНм08-03-591-02', name: 'Розетка штепсельная', sourceVolume: 2.16,
    sourceUnit: '100 шт', workTypeId: null, unitId: null, factor: null, volume: null, planItemId: null,
    marks: [{ code: 'unmatched', text: 'Не сопоставлена: нет вида работы' }], materials: [], labor: [],
    ...(cost ? { cost: { unitCost: 1, total: TOTAL, data: {} } } : {}),
    ...over,
  };
}

const VOR: EstimateAttachment = {
  id: 'vor1', kind: 'vor', estimateId: 'e1', fileName: 'ВОР-1.gsfx', number: null, name: null, programVersion: '16.2.0',
  schemaVersion: null, creationDate: null, currentPriceDate: null, parsed: 1, inFile: 1, chapters: 1, suppliers: null,
  importedAt: '2026-11-08T10:00:00Z', importedBy: 'Иванова А.', version: '5',
};

function serve(cost: boolean, over: Partial<EstimateRow> = {}, materialsUnmatched = 0) {
  vi.mocked(apiClient.get).mockImplementation(async (url: string) => {
    if (url === '/plan/estimates/e1') return { data: estimate(cost, materialsUnmatched) } as never;
    if (url === '/plan/estimates/e1/conjuncture') return { data: [] } as never;
    if (url === '/plan/estimates/e1/volume-statements') return { data: [VOR] } as never;
    if (url === '/plan/volume-statements/vor1/lines') return { data: {
      total: 1, offset: 0, lines: [{ id: 'v1', order: 1, chapterIndex: 1, chapterCaption: 'Силовое электрооборудование', number: '1',
        caption: 'Прокладка кабеля в лотке', code: null, units: '100 м', quantity: 12.24, formula: null, drawings: null, note: null,
        subordinate: false, parentNumber: null }],
    } } as never;
    if (url === '/plan/revisions/r1/rows') return { data: { items: [line(cost, over)], next: null, ...(cost ? {} : { hidden: HIDDEN }) } } as never;
    if (url === '/plan/revisions/r1/sections')
      return { data: { items: [{ code: '9', name: 'Групповые сети', rows: 1, unmatched: 1, materialsUnmatched: 0, units: [] }] } } as never;
    if (url === '/work-types') return { data: [] } as never;
    throw new Error(`неожиданный адрес ${url}`);
  });
}

/** Что лежит в состоянии перехода сейчас — то, что вернут «Назад» и перезагрузка. */
function HistoryState() {
  const location = useLocation();
  return <>
    <output data-testid="history-state">{JSON.stringify(location.state ?? null)}</output>
    <output data-testid="search">{location.search}</output>
  </>;
}

function mount(state?: unknown, search = '') {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[{ pathname: '/estimates/e1', search, state }]}>
        <NavigationGuardProvider><EstimateCard estimateId="e1" back={{ to: '/estimates', label: 'Сметы' }} /></NavigationGuardProvider>
        <HistoryState />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

/** Разделы ЛСР свёрнуты по умолчанию (макет П1) — строку показывает раскрытый раздел. */
async function openSection() {
  fireEvent.click(await screen.findByRole('button', { name: /Раздел 9/ }));
  return screen.findByText('Розетка штепсельная');
}

afterEach(() => { cleanup(); vi.clearAllMocks(); });
beforeEach(() => {
  permissions = ['plan.estimate.read'];
  window.matchMedia = vi.fn().mockReturnValue({ matches: true, addEventListener: vi.fn(), removeEventListener: vi.fn() });
});

describe('переход из окна загрузки', () => {
  it('созданная редакция открыта с отбором «не сопоставлено», а состояние перехода снято', async () => {
    serve(false);
    mount({ revisionId: 'r1', queue: 'unmatched' });
    const chip = await screen.findByRole('button', { name: /Не сопоставлены/ });
    expect(chip.getAttribute('aria-pressed')).toBe('true');
    // «Назад» и перезагрузка вернут к карточке, а не к тому же отбору.
    await waitFor(() => expect(screen.getByTestId('history-state').textContent).toBe('null'));
    expect(chip.getAttribute('aria-pressed')).toBe('true');
  });
});

it('ссылка из предупреждения открывает несопоставленные строки действующей редакции', async () => {
  serve(false);
  const base = vi.mocked(apiClient.get).getMockImplementation()!;
  const current = estimate(false);
  const first = current.revisions[0];
  const newer = { ...first, id: 'r2', number: 2, current: false, unmatched: 0 };
  vi.mocked(apiClient.get).mockImplementation(async (url, config) => {
    if (url === '/plan/estimates/e1') return { data: { ...current, revisions: [newer, first] } } as never;
    if (url === '/plan/revisions/r1/rows') return { data: { items: [line(false),
      line(false, { id: 'mapped', name: 'Уже сопоставлено', marks: [] }),
    ], next: null, hidden: HIDDEN } } as never;
    return base(url, config);
  });
  mount(undefined, '?revision=r1&queue=unmatched');

  const unmatched = await screen.findByRole('button', { name: /Не сопоставлены/ });
  expect(unmatched.getAttribute('aria-pressed')).toBe('true');
  await screen.findByText('Розетка штепсельная');
  expect(screen.queryByText('Уже сопоставлено')).toBeNull();
  expect(vi.mocked(apiClient.get).mock.calls.some(([url]) => url === '/plan/revisions/r1/rows')).toBe(true);
  expect(screen.getByTestId('search').textContent).toBe('?revision=r1&queue=unmatched');
});

it.each([false, true])('переходит из материалов к строке старой редакции с сохранением охраны черновика (%s)', async dirty => {
  if (dirty) permissions.push('plan.estimate.edit');
  serve(false);
  const original = vi.mocked(apiClient.get).getMockImplementation()!;
  const current = estimate(false);
  const old = { ...current.revisions[0], current: false };
  const newer = { ...old, id: 'r2', number: 2, current: true };
  const lateRow = line(false, { id: 'late-row', order: 1200, number: '1200', name: 'Прокладка кабеля за пределами первой страницы', marks: [] });
  const fact = { key: 'shift', accepted: 21, remaining: 21, date: '2026-12-07', shift: 'day', sectionId: null,
    sectionName: null, unitId: 'metre', state: 'unallocated' };
  vi.mocked(apiClient.get).mockImplementation(async (url, config) => {
    if (url === '/plan/estimates/e1') return { data: { ...current, currentRevisionId: newer.id,
      currentRevisionNumber: newer.number, revisions: [newer, old] } } as never;
    if (url === '/plan/imports') return { data: [] } as never;
    if (url === '/common-data/metre') return { data: { displayName: 'м' } } as never;
    if (url === '/plan/revisions/r1/position-progress') return { data: { constructionId: 'c1', state: 'ok',
      canAllocate: true, diagnostics: null, next: null, items: [{ rowId: 'l1', unitId: 'metre', plan: 30,
        actual: null, percent: null, state: 'review', facts: [fact] }],
    } } as never;
    if (url === '/plan/constructions/c1/position-progress/allocations/shift') return { data: { fact, version: '1',
      previous: [], targets: [{ revisionId: 'r1', revision: 1, estimateName: current.name, assignmentId: 'a1',
        rowId: 'l1', rowNumber: '9.4', rowName: 'Розетка штепсельная', plan: 30, editable: true }],
    } } as never;
    if (url === '/plan/revisions/r1/rows') return { data: config?.params?.cursor
      ? { items: [lateRow], next: null, hidden: HIDDEN }
      : { items: [line(false)], next: '1000', hidden: HIDDEN } } as never;
    if (url === '/plan/revisions/r1/materials') return { data: { items: [{
      key: 'wire', sourceName: 'Кабель', sourceUnit: 'м', sourceCodes: ['ФСБЦ-1'], justifications: ['ФСБЦ-1'], resourceId: 'm1',
      rows: 1, standaloneOccurrences: 0, embeddedOccurrences: 1, unmatchedOccurrences: 0, quantity: 3, marks: [],
    }] } } as never;
    if (url === '/plan/revisions/r1/materials/occurrences') return { data: {
      items: [{ id: 'm1', rowId: lateRow.id, rowOrder: lateRow.order, rowNumber: lateRow.number, rowName: lateRow.name,
        section: lateRow.lsrSection, source: 'embedded', code: 'ФСБЦ-1', justification: 'ФСБЦ-1', unit: 'м', quantity: 3, target: null }],
      total: 1, groupTotal: 1, nextOffset: null, targets: [{ target: null, count: 1 }],
      version: '3', frozen: false, hidden: HIDDEN,
    } } as never;
    return original(url, config);
  });
  mount(undefined, '?revision=r1&queue=unmatched');
  if (dirty) {
    fireEvent.click(await screen.findByRole('button', { name: 'Разнести факт' }));
    const input = await screen.findByRole<HTMLInputElement>('textbox', { name: /Факт строки 9.4/ });
    fireEvent.change(input, { target: { value: '12' } });
    fireEvent.click(screen.getByRole('button', { name: 'Новая редакция' }));
    const guard = await screen.findByRole('dialog', { name: 'Несохранённые изменения' });
    expect(screen.queryByRole('dialog', { name: 'Загрузка сметы' })).toBeNull();
    fireEvent.click(within(guard).getByRole('button', { name: 'Отмена' }));
    expect(input.value).toBe('12');
  }
  fireEvent.click(await screen.findByRole('button', { name: 'Материалы' }));
  await screen.findByRole('dialog', { name: 'Материалы редакции № 1' });
  fireEvent.click(await screen.findByRole('button', { name: /Кабель/ }));
  fireEvent.click(await screen.findByRole('button', { name: 'Перейти к строке ЛСР № 1200' }));
  if (dirty) {
    const guard = await screen.findByRole('dialog', { name: 'Несохранённые изменения' });
    fireEvent.click(within(guard).getByRole('button', { name: 'Отмена' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Перейти к строке ЛСР № 1200' }));
    fireEvent.click(within(await screen.findByRole('dialog', { name: 'Несохранённые изменения' }))
      .getByRole('button', { name: 'Не сохранять' }));
  }
  await waitFor(() => expect(document.activeElement?.id).toBe('estimate-lsr-row-late-row'));
  expect(screen.queryByRole('dialog', { name: 'Материалы редакции № 1' })).toBeNull();
  expect(apiClient.get).toHaveBeenCalledWith('/plan/revisions/r1/rows', expect.objectContaining({ params: { cursor: '1000', limit: 1000 } }));
});

describe('карточка сметы и право на стоимость', () => {
  it('без права: колонка стоимости — «скрыто правами», сумм нет ни в таблице, ни у редакции', async () => {
    serve(false);
    mount();
    await openSection();
    const head = screen.getByRole('columnheader', { name: /Стоимость/ });
    expect(head).toBeTruthy();
    expect(screen.getByText('скрыто правами')).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/412\s?806/);
    expect(document.body.textContent).not.toMatch(/итог/);
  });

  it('с правом: стоимость строки и итог редакции видны', async () => {
    permissions = ['plan.estimate.read', 'plan.estimate.cost'];
    serve(true);
    mount();
    await openSection();
    expect(screen.queryByText('скрыто правами')).toBeNull();
    expect(document.body.textContent).toMatch(/итог/);
    expect(document.body.textContent).toMatch(/412\s?806/);
  });

  it('пометка строки — в клетке вида работы, а «Сделать действующей» без права правки не видно', async () => {
    serve(false);
    mount();
    const name = await openSection();
    const tr = name.closest('tr')!;
    expect(within(tr).getByText('не сопоставлена')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Сделать действующей' })).toBeNull();
  });
});

type Material = EstimateRow['materials'][number];
const material = (id: string, marks: Material['marks'], nomenclatureId: string | null = null): Material =>
  ({ id, order: 1, nomenclatureId, sourceName: 'Провод', sourceCode: null, sourceUnit: 'м', quantity: 1, marks });

describe('чипы по материалам (ревью PR #1648)', () => {
  it('«Без номенклатуры» — числом строк: три материала одной строки дают «1», а не счётчик материалов', async () => {
    const unmatched = { code: 'unmatched', text: 'Не сопоставлен: нет позиции номенклатуры' };
    serve(false, { materials: ['a', 'b', 'c'].map(id => material(id, [unmatched])) }, 3);
    mount();
    const chip = await screen.findByRole('button', { name: /Без номенклатуры/ });
    expect(chip.textContent).toMatch(/·\s*1$/);
  });

  it('«Запомнено» видит запомненный материал: чип есть, и у строки пометка «запомнено»', async () => {
    const remembered = { code: 'remembered', text: 'Подставлено из запомненного' };
    serve(false, { materials: [material('a', [remembered], 'n1')] });
    mount();
    const chip = await screen.findByRole('button', { name: /Запомнено/ });
    expect(chip.textContent).toMatch(/·\s*1$/);
    fireEvent.click(chip);
    const tr = (await screen.findByText('Розетка штепсельная')).closest('tr')!;
    expect(within(tr).getByText('запомнено')).toBeTruthy();
  });
});

describe('режим распределения (plan-10, задача 2.3)', () => {
  it('у обычной сметы — переключатель режимов и «распределено N из M» в полосе редакции', async () => {
    serve(false);
    mount();
    expect(await screen.findByText(/распределено 0 из 1/)).toBeTruthy();
    expect(screen.getByText('Распределение')).toBeTruthy();
  });

  it('у сметы на разделе стройки режима нет: её строки целиком в том разделе', async () => {
    serve(false);
    const base = vi.mocked(apiClient.get).getMockImplementation()!;
    vi.mocked(apiClient.get).mockImplementation(async (url: string, config?: unknown) =>
      (url === '/plan/estimates/e1' ? { data: { ...estimate(false), sectionId: 's1' } } as never : base(url, config as never)));
    mount();
    await openSection();
    expect(screen.queryByText('Распределение')).toBeNull();
    expect(screen.queryByText(/распределено \d+ из/)).toBeNull();
  });
});

describe('разделы «Редакции | Приложения» (plan-11, задача 2.2, макет П11 вариант 1)', () => {
  it('ряд primary со счётчиками; редакции — в его панели, ряд редакций со своей панелью', async () => {
    serve(false);
    mount();
    const revisions = await screen.findByRole('tab', { name: 'Редакции 1' });
    expect(revisions.getAttribute('aria-selected')).toBe('true');
    expect(await screen.findByRole('tab', { name: 'Приложения 1' })).toBeTruthy();
    const top = screen.getByRole('tabpanel', { name: 'Редакции 1' });
    // Строки редакции — в панели её вкладки: aria-controls ведёт туда, а не в никуда.
    const revision = within(top).getByRole('tab', { name: 'Ред. 1 · действующая' });
    const panel = within(top).getByRole('tabpanel', { name: 'Ред. 1 · действующая' });
    expect(revision.getAttribute('aria-controls')).toBe(panel.id);
    expect(within(panel).getByText(/распределено 0 из 1/)).toBeTruthy();
    expect(screen.getByTestId('search').textContent).toBe('');
  });

  it('«Приложения» — в адресе; список вместо редакций, «Назад» адреса возвращает к редакциям', async () => {
    serve(false);
    mount();
    fireEvent.click(await screen.findByRole('tab', { name: 'Приложения 1' }));
    await waitFor(() => expect(screen.getByTestId('search').textContent).toBe('?view=attachments'));
    expect(await screen.findByText('Прокладка кабеля в лотке')).toBeTruthy();
    expect(screen.queryByText(/распределено 0 из 1/)).toBeNull();
    fireEvent.click(screen.getByRole('tab', { name: 'Редакции 1' }));
    await waitFor(() => expect(screen.getByTestId('search').textContent).toBe(''));
    expect(await screen.findByText(/распределено 0 из 1/)).toBeTruthy();
  });

  it('по адресу приложения открыт его раздел и оно само, без «Приложить файл» у читающего', async () => {
    serve(false);
    mount(undefined, '?view=attachments&attachment=vor:vor1');
    expect((await screen.findByRole('tab', { name: 'Приложения 1' })).getAttribute('aria-selected')).toBe('true');
    expect(await screen.findByText('Прокладка кабеля в лотке')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Приложить файл…' })).toBeNull();
  });

  it('с правом правки «Приложить файл…» открывает окно приложения к этой смете', async () => {
    permissions = ['plan.estimate.read', 'plan.estimate.edit'];
    serve(false);
    const base = vi.mocked(apiClient.get).getMockImplementation()!;
    vi.mocked(apiClient.get).mockImplementation(async (url: string, config?: unknown) =>
      (url === '/plan/imports' ? { data: [] } as never
        : url === '/files/kinds' ? { data: { unknown: 'application/octet-stream', maxBytes: 50 * 1024 * 1024, kinds: [] } } as never
          : url === '/constructions/c1' ? { data: { id: 'c1', name: 'Корпус 2', sections: [] } } as never
            : base(url, config as never)));
    mount(undefined, '?view=attachments');
    fireEvent.click(await screen.findByRole('button', { name: 'Приложить файл…' }));
    expect(await screen.findByRole('dialog', { name: 'Приложить файл к смете' })).toBeTruthy();
  });
});
