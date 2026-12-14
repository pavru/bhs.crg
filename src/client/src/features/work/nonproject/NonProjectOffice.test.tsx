// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { MemoryRouter } from 'react-router';
import { apiClient } from '@/shared/api/client';
import type { NonProjectReport } from '@/shared/api/nonProjectWork';
import { NonProjectReview } from './NonProjectReview';
import { NonProjectOffice } from './NonProjectOffice';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn(), put: vi.fn() } }));
vi.mock('@/shared/hooks/useLocale', async importOriginal => ({
  ...(await importOriginal<typeof import('@/shared/hooks/useLocale')>()),
  useLocale: () => ['ru-RU', () => {}, 'idle'],
}));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

function renderReview(url = '/work-review?tab=nonproject') {
  return render(<MemoryRouter initialEntries={[url]}>
    <QueryClientProvider client={new QueryClient()}><NonProjectReview /></QueryClientProvider>
  </MemoryRouter>);
}

function cardResponse(report: object, items: object[] = [], atClosingVersion: number | null = null) {
  return { data: { report, history: { items, atClosingVersion } } };
}

async function chooseVersion(label: string) {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  fireEvent.keyDown(await screen.findByRole('combobox', { name: 'Версия отчёта' }), { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: label }));
}

it('показывает пометку изменения принятого в очереди и раскрытой карточке', async () => {
  const report = { id: 'report', employeeName: 'Иван', shift: 'day', date: '2026-12-13', hours: 2, version: 'v1',
    marks: [{ code: 'accepted-changed', text: 'изменение принятого' }], status: 'submitted', lines: [] };
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (config?.params?.includeVersions) return cardResponse(report);
    return { data: { items: path.endsWith('/queue') ? [report] : [], more: false } };
  });
  renderReview();
  expect(await screen.findByText('изменение принятого')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Открыть отчёт' }));
  await screen.findByRole('button', { name: 'Принять отчёт' });
  expect(screen.getByText('изменение принятого')).toBeTruthy();
  expect(screen.getByRole('button', { name: 'Принять отчёт' })).toBeTruthy();
});

it('показывает принимающему единицу объёма и журнал правок после подачи', async () => {
  const report = { id: 'report', employeeName: 'Иван', shift: 'day', date: '2026-12-13', hours: 2, version: 'v2',
    lines: [
      { id: 'line', workTypeId: 'tray', workTypeName: 'Монтаж лотка', volume: 12, unitName: 'м' },
      { id: 'other', workTypeId: 'cable', workTypeName: 'Прокладка кабеля', volume: 12, unitName: 'м' },
    ] };
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path === '/work/nonproject/reports/queue') return { data: { items: [report], more: false } };
    if (config?.params?.includeVersions) return cardResponse(report);
    expect(path).toBe('/work/nonproject/reports/report/journal');
    return { data: { items: [{
      seq: 5, kind: 'updated', author: { name: 'Иван' }, afterSubmission: true,
      serverTime: '2026-12-13T10:00:00Z', changes: [
        { line: 'line', lineNumber: 1, lineTitle: 'Монтаж лотка', field: 'volume', before: 10, after: 12 },
        { line: 'line', lineNumber: 1, lineTitle: 'Монтаж лотка', field: 'workTypeId', before: 'cable', after: 'tray',
          beforeLabel: 'Прокладка кабеля', afterLabel: 'Монтаж лотка' },
      ],
    }, {
      seq: 4, kind: 'updated', author: { name: 'Иван' }, afterSubmission: false,
      serverTime: '2026-12-13T09:00:00Z', changes: [],
    }, {
      seq: 3, kind: 'submitted', author: { name: 'Иван' }, afterSubmission: false,
      serverTime: '2026-12-13T08:30:00Z', changes: [],
    }, {
      seq: 2, kind: 'updated', author: { name: 'Иван' }, afterSubmission: false,
      serverTime: '2026-12-13T08:15:00Z', changes: [
        { line: 'line', lineNumber: 1, lineTitle: 'Прокладка кабеля', field: 'volume', before: 8, after: 10 },
      ],
    }, {
      seq: 1, kind: 'returned', author: { name: 'Анна' }, afterSubmission: false,
      serverTime: '2026-12-13T08:00:00Z', comment: 'Уточните объём', changes: [],
    }] } };
  });
  renderReview();
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть отчёт' }));
  expect(await screen.findByRole('heading', { name: 'Прокладка кабеля' })).toBeTruthy();
  expect(screen.getByText('Строка 2')).toBeTruthy();
  expect(screen.getAllByText('Объём · 12 м')).toHaveLength(2);
  const journal = screen.getByRole('region', { name: 'Журнал отчёта' });
  expect(await within(journal).findByText(/правка после подачи/)).toBeTruthy();
  expect(within(journal).getByText('Отчёт сохранён без изменений')).toBeTruthy();
  expect(within(journal).getAllByText(/правка после подачи/)).toHaveLength(1);
  expect(within(journal).getByText('Строка 1 · Прокладка кабеля · Объём · 8 → 10')).toBeTruthy();
  expect(within(journal).getByText('Строка 1 · Монтаж лотка · Объём · 10 → 12')).toBeTruthy();
  expect(within(journal).getByText('Строка 1 · Монтаж лотка · Вид работы · Прокладка кабеля → Монтаж лотка')).toBeTruthy();
});

it('даёт принимающему исправить закрытый отчёт новой версией с причиной', async () => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  let report = { id: 'report', employeeId: 'employee', employeeName: 'Иван', shift: 'day', date: '2026-12-13',
    hours: 2, status: 'accepted', periodClosed: true, currentVersion: 1, version: 'v1',
    lines: [{ id: 'line', description: 'Склад' }] };
  const original = report;
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path.endsWith('/versions/1')) return { data: original };
    if (config?.params?.includeVersions) return cardResponse(report, report.currentVersion > 1 ? [
      { number: 1, reason: 'Уточнили время', author: { name: 'Анна' }, at: '2026-12-14T01:00:00Z' },
    ] : [], 1);
    return { data: { items: path.endsWith('/queue') && config?.params?.closedPeriod ? [report] : [], more: false } };
  });
  vi.mocked(apiClient.post).mockImplementationOnce(async () => {
    report = { ...report, hours: 3, currentVersion: 2, version: 'v2' };
    return { data: report };
  });
  renderReview();
  fireEvent.keyDown(screen.getByRole('combobox', { name: 'Отчёты' }), { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Закрытый период' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть отчёт' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Исправить отчёт' }));
  expect(screen.queryByRole('button', { name: 'Принять отчёт' })).toBeNull();
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '3' } });
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
  expect((screen.getByRole('button', { name: 'Сохранить новой версией' }) as HTMLButtonElement).disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('Причина исправления'), { target: { value: 'Уточнили время' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить новой версией' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/work/nonproject/reports/report/correction', {
    reason: 'Уточнили время', report: expect.objectContaining({ date: report.date, shift: 'day', hours: 3, lines: report.lines }),
  }, { headers: { 'If-Match': 'v1' } }));
  expect(await screen.findByText('Период закрыт · версия 2')).toBeTruthy();
  await chooseVersion('Версия 1 · на момент закрытия');
  expect(await screen.findByText('Часы за смену · 2')).toBeTruthy();
  expect(screen.getByText('Причина исправления · Уточнили время')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Исправить отчёт' })).toBeNull();
  await chooseVersion('Версия 2 · действующая');
  expect(await screen.findByText('Часы за смену · 3')).toBeTruthy();
});

it.each(['removed', 'detached', 'linked'] as const)('при сверке исправления возвращает ввод с учётом связи (%s)', async serverLine => {
  const fact = { id: 'line', workTypeId: 'cable', workTypeName: 'Кабель', unitId: 'm', unitName: 'м',
    volume: 2, dailyAssignmentId: 'task', assignmentCancelled: true };
  const report: NonProjectReport = { id: 'report', employeeId: 'employee', employeeName: 'Иван', shift: 'day', date: '2026-12-13',
    hours: 2, status: 'accepted', periodClosed: true, currentVersion: 1, version: 'v1', lines: [fact] };
  const linked = serverLine === 'linked';
  const existing = { ...fact, volume: 4, dailyAssignmentId: linked ? fact.dailyAssignmentId : null, assignmentCancelled: linked };
  const remote = { ...report, currentVersion: 2, version: 'v2', lines: serverLine === 'removed' ? [] : [existing] };
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path === '/work/nonproject/reports/report') return config?.params?.includeVersions
      ? cardResponse(report) : { data: remote };
    return { data: { items: [], more: false } };
  });
  vi.mocked(apiClient.post).mockRejectedValueOnce({ response: { status: 409 } }).mockResolvedValueOnce({ data: remote });

  renderReview('/work-review?tab=nonproject&nonProjectReport=report');
  fireEvent.click(await screen.findByRole('button', { name: 'Исправить отчёт' }));
  fireEvent.change(screen.getByLabelText('Объём (необязательно), м'), { target: { value: '5' } });
  fireEvent.change(screen.getByLabelText('Комментарий к строке'), { target: { value: 'Подтверждённый объём' } });
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
  fireEvent.change(screen.getByLabelText('Причина исправления'), { target: { value: 'Уточнили объём' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить новой версией' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сверить' }));
  fireEvent.click(await screen.findByRole('checkbox', {
    name: linked ? /^Взять из формы ·/ : /Взять из формы без связи с отменённым заданием/,
  }));
  fireEvent.click(screen.getByRole('button', { name: 'Применить к форме' }));
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить новой версией' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenNthCalledWith(2, '/work/nonproject/reports/report/correction', {
    reason: 'Уточнили объём', report: expect.objectContaining({ lines: [
      { ...existing, volume: 5, comment: 'Подтверждённый объём' },
    ] }),
  }, { headers: { 'If-Match': 'v2' } }));
});

it.each([true, false])('сверяет потерянный ответ перед повтором, запись уже есть: %s', async recorded => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  let report = { id: 'report', employeeId: 'employee', employeeName: 'Иван', shift: 'day', date: '2026-12-13',
    hours: 2, status: 'accepted', periodClosed: true, currentVersion: 1, version: 'v1', lines: [] };
  let changeId: string | undefined;
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path.endsWith('/journal')) return { data: { items: recorded && changeId ? [{
      changeId, seq: 2, kind: 'corrected', author: { name: 'Анна' }, comment: 'Уточнили время',
      serverTime: '2026-12-14T01:00:00Z',
    }] : [] } };
    if (path.endsWith('/reports/report')) return config?.params?.includeVersions ? cardResponse(report) : { data: report };
    return { data: { items: path.endsWith('/queue') && config?.params?.closedPeriod ? [report] : [], more: false } };
  });
  vi.mocked(apiClient.post).mockImplementationOnce(async (_path, payload) => {
    changeId = (payload as { report: { changeId: string } }).report.changeId;
    if (recorded) report = { ...report, hours: 3, currentVersion: 2, version: 'v2' };
    throw new Error('Ответ потерян');
  }).mockImplementationOnce(async () => {
    report = { ...report, hours: 3, currentVersion: 2, version: 'v2' };
    return { data: report };
  });
  renderReview();
  fireEvent.keyDown(screen.getByRole('combobox', { name: 'Отчёты' }), { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Закрытый период' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть отчёт' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Исправить отчёт' }));
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '3' } });
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
  const reason = screen.getByLabelText('Причина исправления') as HTMLTextAreaElement;
  fireEvent.change(reason, { target: { value: 'Уточнили время' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить новой версией' }));
  const inspect = await screen.findByRole('button', { name: 'Проверить версию и журнал' });
  expect((screen.getByRole('button', { name: 'Сохранить новой версией' }) as HTMLButtonElement).disabled).toBe(true);
  fireEvent.click(inspect);
  expect(await screen.findByRole('region', { name: 'Журнал отчёта' })).toBeTruthy();
  expect(reason.value).toBe('Уточнили время');
  if (recorded) {
    fireEvent.click(await screen.findByRole('button', { name: 'Открыть действующую версию' }));
    expect(apiClient.post).toHaveBeenCalledTimes(1);
  } else {
    fireEvent.click(await screen.findByRole('button', { name: 'Повторить отправку' }));
    await waitFor(() => expect(apiClient.post).toHaveBeenCalledTimes(2));
    expect(vi.mocked(apiClient.post).mock.calls[1]).toEqual(vi.mocked(apiClient.post).mock.calls[0]);
  }
  expect(await screen.findByText('Период закрыт · версия 2')).toBeTruthy();
});

it.each([true, false])('открывает актуальную карточку и снимок при закрытом или открытом периоде: %s', async closed => {
  const cached = { id: 'report', employeeId: 'employee', employeeName: 'Иван', shift: 'day', date: '2026-12-13',
    hours: 2, status: 'accepted', periodClosed: true, currentVersion: 2, version: 'v2', lines: [] };
  const current = { ...cached, hours: 3, periodClosed: closed, currentVersion: 3, version: 'v3' };
  const history = [{ number: 2, reason: 'Уточнили время', author: { name: 'Анна' }, at: '2026-12-14T01:00:00Z' }];
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (config?.params?.includeVersions) return cardResponse(current, history, closed ? 2 : null);
    if (path.endsWith('/versions/2')) return { data: cached };
    const listed = closed ? config?.params?.closedPeriod : config?.params?.corrected;
    return { data: { items: path.endsWith('/queue') && listed ? [closed ? cached : current] : [], more: false } };
  });
  if (closed) {
    renderReview('/work-review?tab=nonproject&nonProjectList=closed');
    fireEvent.click(await screen.findByRole('button', { name: 'Открыть отчёт' }));
    expect(await screen.findByText('Часы за смену · 3')).toBeTruthy();
    await chooseVersion('Версия 2 · на момент закрытия');
  } else {
    renderReview('/work-review?tab=nonproject&nonProjectReport=report&version=2');
  }
  expect(await screen.findByText('Часы за смену · 2')).toBeTruthy();
  expect(screen.getByText('Причина исправления · Уточнили время')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Исправить отчёт' })).toBeNull();
  await chooseVersion('Версия 3 · действующая');
  expect(await screen.findByText('Часы за смену · 3')).toBeTruthy();
  if (!closed) {
    expect(screen.queryByRole('button', { name: 'Исправить отчёт' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Свернуть отчёт' }));
    fireEvent.keyDown(screen.getByRole('combobox', { name: 'Отчёты' }), { key: 'Enter' });
    fireEvent.click(await screen.findByRole('option', { name: 'С исправлениями' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Открыть отчёт' }));
    expect(await screen.findByText('Часы за смену · 3')).toBeTruthy();
  }
});

it('показывает менеджеру принятый объём с единицей задания', async () => {
  const date = '2026-12-13';
  vi.mocked(apiClient.get).mockResolvedValue({ data: { date, items: [
    { id: 'task', name: 'Прокладка кабеля', acceptedFacts: 1, acceptedVolume: 12, unitName: 'м' },
    { id: 'other', name: 'Склад', acceptedFacts: 1, acceptedVolume: null },
  ] } });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectOffice date={date} onDate={vi.fn()} /></QueryClientProvider>);
  expect(await screen.findByText('Выполнено · 12 м')).toBeTruthy();
  expect(screen.getByText('Выполнено · без объёма')).toBeTruthy();
});

it('поясняет усечение списка монтажников и снимает подсказку после уточнения поиска', async () => {
  const date = '2026-12-13';
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path.endsWith('/candidates')) return { data: { more: !config?.params?.q, items: [
      { employeeId: 'employee', name: 'Иван' },
    ] } };
    return { data: { date, items: [] } };
  });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectOffice date={date} onDate={vi.fn()} /></QueryClientProvider>);
  fireEvent.click(screen.getByRole('button', { name: 'Выдать задание' }));
  const hint = /Показаны не все монтажники. Уточните имя или табельный номер/;
  expect(await screen.findByText(hint)).toBeTruthy();
  fireEvent.change(screen.getByLabelText('Поиск монтажника'), { target: { value: 'Иван' } });
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith(
    '/work/nonproject/assignments/candidates', expect.objectContaining({ params: { date, q: 'Иван' } }),
  ));
  await waitFor(() => expect(screen.queryByText(hint)).toBeNull());
});

it('сохраняет имя выбранного монтажника при смене результатов поиска', async () => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  const date = '2026-12-13';
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path.endsWith('/candidates')) return { data: { items: config?.params?.q ? [] : [
      { employeeId: 'original', name: 'Иван' }, { employeeId: 'replacement', name: 'Пётр' },
    ] } };
    return { data: { date, items: [
      { id: 'assignment', employeeId: 'original', employeeName: 'Иван', name: 'Склад', date, version: 'v1' },
    ] } };
  });
  vi.mocked(apiClient.post).mockResolvedValue({ data: {} });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><NonProjectOffice date={date} onDate={vi.fn()} /></QueryClientProvider>);

  fireEvent.click(await screen.findByRole('button', { name: 'Перевыдать' }));
  const employee = screen.getByRole('combobox', { name: 'Монтажник' });
  fireEvent.keyDown(employee, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Пётр' }));
  fireEvent.change(screen.getByLabelText('Поиск монтажника'), { target: { value: 'Сергей' } });
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith(
    '/work/nonproject/assignments/candidates', expect.objectContaining({ params: { date, q: 'Сергей' } }),
  ));
  fireEvent.keyDown(employee, { key: 'Enter' });
  await waitFor(() => expect(screen.queryByRole('option', { name: 'Иван' })).toBeNull());
  expect(screen.getByRole('option', { name: 'Пётр' })).toBeTruthy();
  fireEvent.click(screen.getByRole('option', { name: 'Пётр' }));
  fireEvent.click(screen.getByRole('button', { name: 'Перевыдать задание' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith(
    '/work/nonproject/assignments/assignment/replace',
    expect.objectContaining({ assignment: expect.objectContaining({ employeeId: 'replacement' }) }),
    { headers: { 'If-Match': 'v1' } },
  ));
});

it('показывает выбранный вид работы при перевыдаче после смены поиска', async () => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  const date = '2026-12-13';
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path.endsWith('/candidates')) return { data: { items: [] } };
    if (path.endsWith('/work-types')) return { data: { items: config?.params?.q ? [] : [
      { id: 'old-work', name: 'Прокладка кабеля', unitId: 'm' },
      { id: 'new-work', name: 'Установка розеток', unitId: 'pcs' },
    ] } };
    return { data: { date, items: [
      { id: 'assignment', employeeId: 'original', employeeName: 'Иван', name: 'Прокладка кабеля',
        workTypeId: 'old-work', unitId: 'm', date, version: 'v1' },
    ] } };
  });
  vi.mocked(apiClient.post).mockResolvedValue({ data: {} });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><NonProjectOffice date={date} onDate={vi.fn()} /></QueryClientProvider>);

  fireEvent.click(await screen.findByRole('button', { name: 'Перевыдать' }));
  const work = screen.getByRole('combobox', { name: 'Вид работы' });
  fireEvent.keyDown(work, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Установка розеток' }));
  fireEvent.change(screen.getByLabelText('Поиск вида работы'), { target: { value: 'другое' } });
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith(
    '/work/nonproject/assignments/catalog/work-types', expect.objectContaining({ params: { q: 'другое' } }),
  ));
  fireEvent.keyDown(work, { key: 'Enter' });
  await waitFor(() => expect(screen.queryByRole('option', { name: 'Прокладка кабеля' })).toBeNull());
  fireEvent.click(screen.getByRole('option', { name: 'Установка розеток' }));
  fireEvent.click(screen.getByRole('button', { name: 'Перевыдать задание' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith(
    '/work/nonproject/assignments/assignment/replace',
    expect.objectContaining({ assignment: expect.objectContaining({ workTypeId: 'new-work' }) }),
    { headers: { 'If-Match': 'v1' } },
  ));
});

it('ответ на выдачу сохраняет открытый позже редактор другого задания', async () => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  const date = '2026-12-13';
  const path = '/work/nonproject/assignments';
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url.endsWith('/candidates')) return { data: { items: [{ employeeId: 'employee', name: 'Иван' }] } };
    if (url.endsWith('/work-types')) return { data: { items: [] } };
    return { data: { date, items: [
      { id: 'another-task', employeeId: 'employee', employeeName: 'Иван', name: 'Инструмент', date, version: 'v1' },
    ] } };
  });
  let complete!: (reply: { data: object }) => void;
  const pending = new Promise<{ data: object }>(resolve => { complete = resolve; });
  vi.mocked(apiClient.put).mockReturnValueOnce(pending);
  render(<QueryClientProvider client={new QueryClient()}><NonProjectOffice date={date} onDate={vi.fn()} /></QueryClientProvider>);

  fireEvent.click(screen.getByRole('button', { name: 'Выдать задание' }));
  fireEvent.keyDown(screen.getByRole('combobox', { name: 'Монтажник' }), { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Иван' }));
  fireEvent.click(screen.getByRole('radio', { name: 'Свободное описание' }));
  fireEvent.change(screen.getByRole('textbox', { name: 'Описание работы' }), { target: { value: 'Склад' } });
  fireEvent.click(screen.getAllByRole('button', { name: 'Выдать задание' }).at(-1)!);
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledTimes(1));

  fireEvent.click(await screen.findByRole('button', { name: 'Перевыдать' }));
  fireEvent.change(screen.getByRole('textbox', { name: 'Описание работы' }), { target: { value: 'Ремонт инструмента' } });
  const reads = vi.mocked(apiClient.get).mock.calls.filter(([url]) => url === path).length;
  await act(async () => { complete({ data: {} }); await pending; });
  await waitFor(() => expect(vi.mocked(apiClient.get).mock.calls.filter(([url]) => url === path).length).toBeGreaterThan(reads));
  expect(screen.getByDisplayValue('Ремонт инструмента')).toBeTruthy();
  expect(screen.getByRole('button', { name: 'Перевыдать задание' })).toBeTruthy();
});

it('позволяет перевыдать тот же вид работы с новой единицей справочника', async () => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  const date = '2026-12-13';
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/candidates')) return { data: { items: [] } };
    if (path.endsWith('/work-types')) return { data: { items: [
      { id: 'cable', name: 'Прокладка кабеля', unitId: 'pcs', unitName: 'шт' },
    ] } };
    return { data: { date, items: [
      { id: 'assignment', employeeId: 'employee', employeeName: 'Иван', name: 'Прокладка кабеля',
        workTypeId: 'cable', unitId: 'm', unitName: 'м', date, version: 'v1' },
    ] } };
  });
  vi.mocked(apiClient.post).mockResolvedValue({ data: {} });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectOffice date={date} onDate={vi.fn()} /></QueryClientProvider>);

  fireEvent.click(await screen.findByRole('button', { name: 'Перевыдать' }));
  const work = screen.getByRole('combobox', { name: 'Вид работы' });
  expect(work.textContent).toContain('Прокладка кабеля · м');
  fireEvent.keyDown(work, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Прокладка кабеля · шт' }));
  expect(work.textContent).toContain('Прокладка кабеля · шт');
  fireEvent.click(screen.getByRole('button', { name: 'Перевыдать задание' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith(
    '/work/nonproject/assignments/assignment/replace',
    expect.objectContaining({ assignment: expect.objectContaining({ employeeId: 'employee', date, workTypeId: 'cable', unitId: 'pcs' }) }),
    { headers: { 'If-Match': 'v1' } },
  ));
});

it.each(['Выдать задание', 'Перевыдать задание'])('%s блокируется при ошибке в дате', async action => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  const date = '2026-03-31';
  const replacing = action === 'Перевыдать задание';
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/candidates')) return { data: { items: [{ employeeId: 'e', name: 'Иван' }] } };
    if (path.endsWith('/work-types')) return { data: { items: [] } };
    return { data: { date, items: [
      { id: 'a', employeeId: 'e', employeeName: 'Иван', name: 'Склад', date, version: 'v1' },
    ] } };
  });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><NonProjectOffice date={date} onDate={vi.fn()} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: replacing ? 'Перевыдать' : 'Выдать задание' }));
  if (!replacing) {
    fireEvent.keyDown(screen.getByRole('combobox', { name: 'Монтажник' }), { key: 'Enter' });
    fireEvent.click(await screen.findByRole('option', { name: 'Иван' }));
    fireEvent.click(screen.getByRole('radio', { name: 'Свободное описание' }));
    fireEvent.change(screen.getByRole('textbox', { name: 'Описание работы' }), { target: { value: 'Склад' } });
  }
  const submit = screen.getAllByRole<HTMLButtonElement>('button', { name: action }).at(-1)!;
  const field = within(screen.getByRole('group', { name: /Дата выдачи задания/ }));
  const month = field.getByPlaceholderText('ММ');
  expect(submit.disabled).toBe(false);
  fireEvent.focus(month);
  for (const value of ['0', '02']) {
    fireEvent.change(month, { target: { value } });
    expect(submit.disabled).toBe(true);
    fireEvent.click(submit);
    expect(apiClient.put).not.toHaveBeenCalled();
    expect(apiClient.post).not.toHaveBeenCalled();
  }
  fireEvent.change(month, { target: { value: '05' } });
  expect(submit.disabled).toBe(false);
  fireEvent.click(submit);
  const request = replacing ? apiClient.post : apiClient.put;
  await waitFor(() => expect(request).toHaveBeenCalledTimes(1));
  const body = vi.mocked(request).mock.calls[0][1] as { date?: string; assignment?: { date: string } };
  expect(replacing ? body.assignment?.date : body.date).toBe('2026-05-31');
});
