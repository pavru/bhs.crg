// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { assignmentReportContextKey, type AssignmentRow, type AssignmentWorkKind, type DailyAssignment, type WorkBalance } from '@/shared/api/dailyAssignments';
import type { ReportInput, WorkReport } from '@/shared/api/workReports';
import { formatDatePrecise } from '@/shared/format/format';
import { DailyAssignmentsPage } from './DailyAssignmentsPage';
import { MyAssignmentsPage } from './MyAssignmentsPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));
beforeEach(() => vi.resetAllMocks());
beforeEach(() => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => {};
});
afterEach(cleanup);

const row: AssignmentRow = {
  id: 'row', name: 'Монтаж лотка', workTypeId: 'type', sectionId: 'section', sectionName: 'Этаж 2',
  unitId: 'unit', unitName: 'м', plannedVolume: 12, excluded: false, state: 'assigned', version: 'v1',
};
const pendingBalance: WorkBalance = {
  scheduleWorkId: 'work', name: 'Прокладка кабеля', unitName: 'м', total: 80, accepted: 20,
  submitted: 60, remaining: 60, available: 0, state: 'pending', needsCrewReview: false,
};
const site = {
  constructionId: 'a', name: 'Маяк', date: '2026-12-07', sections: [{ id: 'section', name: 'Этаж 2' }],
  source: { state: 'not-connected', version: '0', options: [] },
  employees: [{ employeeId: 'e', name: 'Монтажник', assigned: true, items: [row] }],
} satisfies DailyAssignment;

function mount(page: 'office' | 'own', path = '/',
  client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } })) {
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}>
    {page === 'office' ? <DailyAssignmentsPage /> : <MyAssignmentsPage />}
  </MemoryRouter></QueryClientProvider>);
  return client;
}

function setupOffice(read: (date?: string) => DailyAssignment = () => site) {
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path === '/account/access') return { data: { permissions: ['work.assignment.edit'], modules: [] } };
    if (path.endsWith('/catalog/work-types')) return { data: { items: [{ id: 'type', name: 'Монтаж лотка', unitName: 'м' }] } };
    if (path.endsWith('/sites/a')) return { data: read(config?.params?.date) };
    return { data: { items: [{ id: 'a', name: 'Маяк', today: '2026-12-07' }] } };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: {} });
}

async function select(label: string, value: string) {
  const field = await screen.findByRole('combobox', { name: label });
  await waitFor(() => expect((field as HTMLButtonElement).disabled).toBe(false));
  fireEvent.keyDown(field, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: value }));
}

it('берёт завтра от местного дня стройки и показывает полный резерв без строки монтажника', async () => {
  setupOffice(date => ({ ...site, date: date ?? site.date, workBalances: [pendingBalance],
    employees: [{ ...site.employees[0], items: [] }] }));
  mount('office');
  fireEvent.click(await screen.findByRole('button', { name: 'Завтра' }));
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith(
    '/work/daily-assignments/sites/a', expect.objectContaining({ params: { date: '2026-12-08' } })));
  const balances = await screen.findByRole('region', { name: 'Объёмы по графику' });
  expect(within(balances).getAllByText('Объём на приёмке').length).toBeGreaterThan(0);
  expect(within(balances).getAllByText(/0\sм/).length).toBeGreaterThan(0);
  expect(screen.getByText('На эту дату работ нет')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Действия: Прокладка кабеля' })).toBeNull();
});

it('перечитывает общий объём при возврате на экран до истечения свежести кеша', async () => {
  let balance = pendingBalance;
  setupOffice(() => ({ ...site, workBalances: [balance] }));
  const client = mount('office');
  expect((await screen.findAllByText('Объём на приёмке')).length).toBeGreaterThan(0);

  cleanup();
  balance = { ...pendingBalance, accepted: 80, submitted: 0, remaining: 0, state: 'completed' };
  mount('office', '/', client);
  expect((await screen.findAllByText('Общий объём выполнен')).length).toBeGreaterThan(0);
});

it('сохраняет выбранный график с версией источника и перечитывает стройку', async () => {
  const options = [{ id: 'one', name: 'Первый' }, { id: 'two', name: 'Второй' }];
  let source: DailyAssignment['source'] = { state: 'choose', options, version: '0' };
  setupOffice(() => ({ ...site, source }));
  vi.mocked(apiClient.put).mockImplementation(async () => {
    source = { state: 'ready', options, configuredId: 'two', scheduleId: 'two', version: 'v2' };
    return { data: source };
  });
  mount('office');
  expect(await screen.findByText(/Выберите один график/)).toBeTruthy();
  await select('Источник заданий', 'Второй');
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить источник' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    '/work/daily-assignments/sites/a/source/two', {}, { headers: { 'If-Match': '0' } }));
  await waitFor(() => expect(screen.queryByText(/Выберите один график/)).toBeNull());
  expect(screen.queryByRole('button', { name: 'Сохранить источник' })).toBeNull();
});

it('добавляет работу без Plan и дневного объёма с If-Match: 0 и обновляет свои задания', async () => {
  setupOffice();
  const client = mount('office');
  client.setQueryData(['work', 'daily-assignments', 'mine', null], { items: [] });
  expect(await screen.findByText(/Plan выключен/)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Добавить работу' }));
  await select('Вид работы', 'Монтаж лотка');
  const dialog = screen.getByRole('dialog', { name: 'Добавить работу' });
  fireEvent.click(within(dialog).getByRole('button', { name: 'Добавить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    expect.stringMatching(/sites\/a\/employees\/e\/dates\/2026-12-07\/manual\//),
    { workTypeId: 'type', sectionId: null, plannedVolume: null }, { headers: { 'If-Match': '0' } }));
  await waitFor(() => expect(client.getQueryState(['work', 'daily-assignments', 'mine', null])?.isInvalidated).toBe(true));
});

it('при 409 сохраняет ввод и ждёт повторного действия с новой версией', async () => {
  let current = row;
  setupOffice(() => ({ ...site, employees: [{ ...site.employees[0], items: [current] }] }));
  vi.mocked(apiClient.put).mockImplementationOnce(async () => {
    current = { ...row, version: 'v2', plannedVolume: 15 };
    throw { isAxiosError: true, response: { status: 409, data: { error: 'Строка изменилась' } } };
  });
  mount('office');
  fireEvent.pointerDown(await screen.findByRole('button', { name: 'Действия: Монтаж лотка' }), { button: 0, ctrlKey: false });
  fireEvent.click(await screen.findByRole('menuitem', { name: 'Уточнить объём' }));
  const dialog = screen.getByRole('dialog', { name: 'Дневной объём' });
  const input = within(dialog).getByRole('textbox', { name: /Дневной объём/ });
  fireEvent.change(input, { target: { value: '40' } });
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
  expect(await within(dialog).findByText(/Сейчас в задании: 15/)).toBeTruthy();
  expect((input as HTMLInputElement).value).toBe('40');
  expect(apiClient.put).toHaveBeenCalledTimes(1);
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/work/daily-assignments/sites/a/manual/row',
    { plannedVolume: 40, excluded: false }, { headers: { 'If-Match': 'v2' } }));
});

it('в Мои задания показывает местные даты строек и отделяет статус работы от личного', async () => {
  const localDates = ['2026-12-07', '2026-12-08'];
  vi.mocked(apiClient.get).mockImplementation(async (_path, config) => ({ data: { items: [
    { ...site, date: config?.params?.date ?? localDates[0],
      employees: [{ ...site.employees[0], assigned: false, items: [{ ...row, scheduleWorkState: 'completed' }] }] },
    { ...site, constructionId: 'b', name: 'Север', date: config?.params?.date ?? localDates[1],
      employees: [{ ...site.employees[0], items: [] }] },
  ] } }));
  mount('own', '/my-assignments?date=2026-12-06');
  await screen.findByText('Общий объём выполнен');
  expect(screen.getByText('Назначено')).toBeTruthy();
  expect(screen.getAllByText(formatDatePrecise('2026-12-06'))).toHaveLength(2);
  fireEvent.click(screen.getByRole('button', { name: 'Сегодня' }));
  await screen.findByText(formatDatePrecise(localDates[1]));
  expect(screen.getByText(formatDatePrecise(localDates[0]))).toBeTruthy();
});

it('переключает разделы клавиатурой, сохраняет дату и стройку из ссылки', async () => {
  const user = userEvent.setup();
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/account/access') return { data: { permissions: ['work.assignment.edit', 'work.nonproject.assign'] } };
    if (path.endsWith('/sites/a')) return { data: site };
    if (path.endsWith('/sites')) return { data: { items: [
      { id: 'other', name: 'Другая стройка', today: site.date }, { id: 'a', name: 'Маяк', today: site.date },
    ] } };
    return { data: { date: site.date, items: [] } };
  });
  mount('office', '/work-daily-assignments?site=a&date=2026-12-07&view=nonproject');
  const current = await screen.findByRole('tab', { name: 'Внепроектные задания', selected: true });
  expect(screen.getAllByRole('tab')).toHaveLength(3);
  expect(screen.getByRole('tabpanel', { name: 'Внепроектные задания' }).id).toBe(current.getAttribute('aria-controls'));
  current.focus();
  await user.keyboard('{ArrowLeft}');
  expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Дневные задания' }));
  expect(current.getAttribute('aria-selected')).toBe('true');
  await user.keyboard('{Enter}');
  expect(screen.getByRole('tabpanel', { name: 'Дневные задания' })).toBeTruthy();
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith(
    '/work/daily-assignments/sites/a', expect.objectContaining({ params: { date: site.date } })));
});

it('показывает руководителю только разрешённые вкладки и открывает внепроектные задания', async () => {
  vi.mocked(apiClient.get).mockImplementation(async path => path === '/account/access'
    ? { data: { permissions: ['work.dailyassignment.all', 'work.nonproject.assign'] } }
    : { data: { date: site.date, items: [] } });
  mount('office', '/work-daily-assignments?view=daily');
  expect(await screen.findByRole('tab', { name: 'Дополнительные задания', selected: true })).toBeTruthy();
  expect(screen.queryByRole('tab', { name: 'Дневные задания' })).toBeNull();
  fireEvent.click(screen.getByRole('tab', { name: 'Внепроектные задания' }));
  expect(await screen.findByRole('tabpanel', { name: 'Внепроектные задания' })).toBeTruthy();
});

it('с одним правом выдачи сразу открывает внепроектные задания без запроса строек', async () => {
  vi.mocked(apiClient.get).mockImplementation(async path => path === '/account/access'
    ? { data: { permissions: ['work.nonproject.assign'] } }
    : { data: { date: site.date, items: [] } });
  mount('office', '/work-daily-assignments?view=extra');
  expect(await screen.findByRole('button', { name: 'Выдать задание' })).toBeTruthy();
  expect(screen.queryByRole('tablist')).toBeNull();
  expect(vi.mocked(apiClient.get).mock.calls.map(([url]) => url)).toEqual(['/account/access', '/work/nonproject/assignments']);
});

it('выдаёт из карточки без обычного назначения при отдельном праве руководителя', async () => {
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/account/access') return { data: { permissions: ['work.dailyassignment.all'], modules: [] } };
    if (path.endsWith('/candidates')) return { data: { items: [{ employeeId: 'extra', name: 'Иван', assigned: false }] } };
    if (path.endsWith('/catalog/work-types')) return { data: { items: [{ id: 'type', name: 'Кабель', unitName: 'м' }] } };
    if (path.endsWith('/extra-sites/a')) return { data: { ...site, employees: [], source: null } };
    return { data: { items: [{ id: 'a', name: 'Маяк', today: site.date }] } };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: {} });
  mount('office');
  fireEvent.click(await screen.findByRole('button', { name: 'Новое задание' }));
  await select('Монтажник', 'Иван · без назначения');
  await select('Вид работы', 'Кабель');
  fireEvent.click(screen.getByRole('button', { name: 'Выдать задание' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    expect.stringMatching('/extra-sites/a/employees/extra/dates/2026-12-07/manual/'),
    { workTypeId: 'type', sectionId: null, plannedVolume: null }, { headers: { 'If-Match': '0' } }));
  expect(screen.queryByText('Источник заданий')).toBeNull();
});

it('сохраняет введённый факт при отказе и отличает идентификатор другой смены', async () => {
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/site-report-context')
    ? { data: { restricted: true, periodClosed: false, report: null, kinds: [] } }
    : { data: { items: [{ ...site, employees: [{ ...site.employees[0], items: [{ ...row, isExtra: true }] }] }] } });
  vi.mocked(apiClient.put).mockRejectedValue(new Error('Контрольный отказ'));
  mount('own');
  fireEvent.click(await screen.findByRole('button', { name: 'В отчёт' }));
  const fact = await screen.findByRole('textbox', { name: 'Факт, м' }) as HTMLInputElement;
  const hours = screen.getByRole('textbox', { name: 'Часы за смену' });
  fireEvent.change(fact, { target: { value: '65' } });
  fireEvent.change(hours, { target: { value: '8' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить факт' }));
  expect(await screen.findByText(/Введённые данные сохранены/)).toBeTruthy();
  expect(fact.value).toBe('65');
  const firstPath = vi.mocked(apiClient.put).mock.calls[0][0];
  await select('Смена', 'Ночная');
  const nextFact = await screen.findByRole('textbox', { name: 'Факт, м' });
  fireEvent.change(nextFact, { target: { value: '12' } });
  fireEvent.change(screen.getByRole('textbox', { name: 'Часы за смену' }), { target: { value: '6' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить факт' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledTimes(2));
  expect(vi.mocked(apiClient.put).mock.calls[1][0]).not.toBe(firstPath);
  expect(vi.mocked(apiClient.put).mock.calls[1][1]).toMatchObject({
    shift: 'night', hours: 6, lines: [{ dailyAssignmentId: 'row', volume: 12 }],
  });
});

const ownExtraSite = { ...site, employees: [{ ...site.employees[0], assigned: false, items: [{ ...row, isExtra: true }] }] };
const ownContext = { restricted: true, periodClosed: false, kinds: [], items: ownExtraSite.employees[0].items };

const savedFact: WorkReport = {
  id: 'report', version: 'v1', status: 'draft', employeeId: 'e', employeeName: 'Монтажник',
  constructionId: site.constructionId, constructionName: site.name, date: site.date, shift: 'day', hours: 8,
  note: null, timeZoneId: null, today: site.date, returnComment: null, autoSubmitAt: null, enteredBy: null,
  periodClosed: false, hasExtraAssignmentScope: true, marks: [], versions: [], currentVersion: 1, acceptWouldMark: false,
  lines: [{ id: 'line', dailyAssignmentId: row.id, workTypeId: row.workTypeId, unitId: row.unitId,
    sectionId: row.sectionId ?? null, variantId: null, volume: 65, location: null, comment: null, details: {},
    isCrew: false, materials: [], participants: [], photos: [], crewRole: null }],
};

function mockOwnContext(read: () => WorkReport | null, kinds: () => AssignmentWorkKind[] = () => []) {
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/site-report-context')
    ? { data: { ...ownContext, report: read(), kinds: kinds() } } : { data: { items: [ownExtraSite] } });
}

async function openAssignmentFact() {
  fireEvent.click(await screen.findByRole('button', { name: 'В отчёт' }));
  const fact = await screen.findByRole<HTMLInputElement>('textbox', { name: 'Факт, м' });
  const hours = screen.getByRole<HTMLInputElement>('textbox', { name: 'Часы за смену' });
  return { fact, hours, save: screen.getByRole<HTMLButtonElement>('button', { name: 'Сохранить факт' }) };
}

async function enterAssignmentFact() {
  const fields = await openAssignmentFact();
  fireEvent.change(fields.fact, { target: { value: '65' } });
  fireEvent.change(fields.hours, { target: { value: '8' } });
  return fields;
}

it('сохраняет версию черновика после фонового чтения и меняет её только по явной сверке', async () => {
  let stored = savedFact;
  mockOwnContext(() => stored, () => [
    { id: row.workTypeId, requiresLocation: stored.version !== 'v1', requiresMaterials: false, variants: [] },
  ]);
  const put = vi.mocked(apiClient.put).mockImplementationOnce(async (_path, _body, config) => {
    if (config?.headers?.['If-Match'] !== stored.version)
      throw { response: { status: 409, data: { error: 'Отчёт изменили' } } };
    return { data: stored };
  }).mockImplementationOnce(async (_path, body) => {
    const input = body as ReportInput;
    stored = { ...stored, version: 'v3', hours: input.hours, lines: input.lines.map(line => ({ ...line, photos: [] })) };
    return { data: stored };
  });

  const client = mount('own');
  const { fact, hours, save } = await openAssignmentFact();
  fireEvent.change(fact, { target: { value: '66' } });
  stored = { ...savedFact, version: 'v2', hours: 9, lines: [{ ...savedFact.lines[0], volume: 70 }] };
  await act(() => client.invalidateQueries({
    queryKey: assignmentReportContextKey(site.constructionId, site.date, 'day'),
  }));
  await waitFor(() => expect(screen.getByRole<HTMLInputElement>('textbox', { name: 'Место' }).required).toBe(true));
  expect(fact.value).toBe('66');
  expect(hours.value).toBe('8');

  fireEvent.click(save);
  await screen.findByText(/Введённые данные сохранены/);
  expect(put).toHaveBeenLastCalledWith(expect.stringMatching('/report$'), expect.objectContaining({
    hours: 8, lines: [expect.objectContaining({ volume: 66 })],
  }), { headers: { 'If-Match': 'v1' } });

  fireEvent.click(screen.getByRole('button', { name: 'Перечитать отчёт' }));
  await waitFor(() => expect(hours.value).toBe('9'));
  expect(fact.value).toBe('66');
  fireEvent.click(save);
  await screen.findByText('Отчёт сохранён.');
  expect(put).toHaveBeenLastCalledWith(expect.stringMatching('/report$'), expect.objectContaining({
    hours: 9, lines: [expect.objectContaining({ volume: 66 })],
  }), { headers: { 'If-Match': 'v2' } });
});

it.each([
  ['1.234', '8', 'Укажите положительный объём числом.'],
  ['65', 'восемь', 'Укажите часы отчёта числом.'],
])('не пишет неоднозначный объём или нечисловые часы (%s, %s)', async (volume, time, message) => {
  mockOwnContext(() => savedFact);
  mount('own');
  const { fact, hours, save } = await openAssignmentFact();
  fireEvent.change(fact, { target: { value: volume } });
  fireEvent.change(hours, { target: { value: time } });
  expect(save.disabled).toBe(true);
  expect(screen.getByText(message)).toBeTruthy();
  fireEvent.click(save);
  expect(apiClient.put).not.toHaveBeenCalled();
  expect(fact.value).toBe(volume);
  expect(hours.value).toBe(time);
});

it('восстанавливает первый запрос после потери ответа и сохраняет последующие правки с версией', async () => {
  let stored: WorkReport | null = null;
  mockOwnContext(() => stored);
  const put = vi.mocked(apiClient.put);
  put.mockImplementationOnce(async (path, body) => {
    const input = body as ReportInput;
    stored = {
      ...savedFact, ...input, id: path.slice(path.lastIndexOf('/') + 1),
      lines: input.lines.map(line => ({ ...line, photos: [] })),
    };
    throw new Error('Ответ потерян');
  }).mockImplementationOnce(async () => ({ data: { ...stored, replayed: true } }))
    .mockImplementationOnce(async (_path, body) => {
      const input = body as ReportInput;
      stored = { ...stored!, hours: input.hours, version: 'v2',
        lines: input.lines.map(line => ({ ...line, photos: [] })) };
      return { data: stored };
    });

  mount('own');
  const { fact, hours, save } = await enterAssignmentFact();
  fireEvent.click(save);
  await screen.findByText(/Введённые данные сохранены/);
  fireEvent.change(fact, { target: { value: '70' } });
  fireEvent.change(hours, { target: { value: '9' } });
  fireEvent.click(save);

  await screen.findByText(/сохраните изменения ещё раз/i);
  expect(put.mock.calls[1]).toEqual(put.mock.calls[0]);
  expect(fact.value).toBe('70');
  expect(hours.value).toBe('9');
  expect(screen.queryByText('Отчёт сохранён.')).toBeNull();

  fireEvent.click(save);
  await screen.findByText('Отчёт сохранён.');
  expect(put).toHaveBeenLastCalledWith(put.mock.calls[0][0], expect.objectContaining({
    hours: 9, lines: [expect.objectContaining({ dailyAssignmentId: 'row', volume: 70 })],
  }), { headers: { 'If-Match': 'v1' } });
});

it.each([false, true])('при повторе создания отделяет последующие правки от уже записанного факта (конфликт объёма: %s)', async overlap => {
  let stored: WorkReport | null = null;
  mockOwnContext(() => stored);
  const put = vi.mocked(apiClient.put);
  put.mockImplementationOnce(async (path, body) => {
    const input = body as ReportInput;
    stored = { ...savedFact, ...input, id: path.slice(path.lastIndexOf('/') + 1),
      lines: input.lines.map(line => ({ ...line, photos: [] })) };
    throw new Error('Ответ потерян');
  }).mockImplementationOnce(async () => ({ data: { ...stored, replayed: true } }))
    .mockImplementationOnce(async (_path, body) => {
      const input = body as ReportInput;
      stored = { ...stored!, hours: input.hours, version: 'v3',
        lines: input.lines.map(line => ({ ...line, photos: [] })) };
      return { data: stored };
    });

  mount('own');
  const { fact, hours, save } = await enterAssignmentFact();
  fireEvent.click(save);
  await screen.findByText(/Введённые данные сохранены/);
  stored = { ...stored!, version: 'v2', lines: [{ ...stored!.lines[0], volume: 70 }] };
  fireEvent.change(hours, { target: { value: '9' } });
  if (overlap) fireEvent.change(fact, { target: { value: '66' } });
  fireEvent.click(save);

  if (overlap) {
    await screen.findByText(/Объём.*70/);
    expect(fact.value).toBe('66');
    expect(save.disabled).toBe(true);
    fireEvent.click(save);
    expect(put).toHaveBeenCalledTimes(2);
    fireEvent.click(screen.getByRole('button', { name: 'Перечитать отчёт' }));
    await waitFor(() => expect(save.disabled).toBe(false));
  } else {
    await screen.findByText(/сохраните изменения ещё раз/i);
    expect(fact.value).toBe('70');
  }
  expect(put.mock.calls[1]).toEqual(put.mock.calls[0]);
  expect(hours.value).toBe('9');
  fireEvent.click(save);
  await screen.findByText('Отчёт сохранён.');
  expect(put).toHaveBeenLastCalledWith(put.mock.calls[0][0], expect.objectContaining({
    hours: 9, lines: [expect.objectContaining({ dailyAssignmentId: 'row', volume: overlap ? 66 : 70 })],
  }), { headers: { 'If-Match': 'v2' } });
});

function mockLostAssignmentCreation(change: (report: WorkReport) => WorkReport, restricted = true) {
  let stored: WorkReport | null = null;
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (!path.endsWith('/site-report-context')) return { data: { items: [ownExtraSite] } };
    const report = stored?.shift === config?.params?.shift ? stored : null;
    return { data: { ...ownContext, restricted, report } };
  });
  const put = vi.mocked(apiClient.put);
  put.mockImplementationOnce(async (path, body) => {
    const input = body as ReportInput;
    stored = change({ ...savedFact, ...input, id: path.slice(path.lastIndexOf('/') + 1), hasExtraAssignmentScope: restricted,
      lines: input.lines.map(line => ({ ...line, photos: [] })) });
    throw new Error('Ответ потерян');
  }).mockImplementationOnce(async () => ({ data: { ...stored, replayed: true } }))
    .mockImplementationOnce(async (path, body) => {
      const input = body as ReportInput;
      stored = { ...savedFact, ...input, id: path.slice(path.lastIndexOf('/') + 1), version: 'v3',
        lines: input.lines.map(line => ({ ...line, photos: [] })) };
      return { data: stored };
    });
  return put;
}

it.each([
  { entered: 66, replaced: 66 },
  { entered: 66, replaced: 70 },
  { entered: 65, replaced: 65 },
])('после замены задания отличает сохранённую связь и создаёт новую строку ($entered, $replaced)', async ({ entered, replaced }) => {
  const put = mockLostAssignmentCreation(report => ({ ...report, version: 'v2',
    lines: [{ ...report.lines[0], dailyAssignmentId: 'other-assignment', workTypeId: 'other-type', volume: replaced }] }));
  mount('own');
  const { fact, hours, save } = await enterAssignmentFact();
  fireEvent.click(save);
  await screen.findByText(/Введённые данные сохранены/);
  fireEvent.change(fact, { target: { value: String(entered) } });
  fireEvent.click(save);

  await screen.findByText(/связь строки с заданием/);
  expect(screen.queryByText('Отчёт сохранён.')).toBeNull();
  expect(fact.value).toBe(String(entered));
  expect(put.mock.calls[1]).toEqual(put.mock.calls[0]);
  expect(save.disabled).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: 'Перечитать отчёт' }));
  await waitFor(() => expect(save.disabled).toBe(false));
  expect(fact.value).toBe(String(entered));
  expect(hours.value).toBe('8');
  fireEvent.click(save);

  await screen.findByText('Отчёт сохранён.');
  const [original, , final] = put.mock.calls;
  const oldLineId = (original[1] as ReportInput).lines[0].id;
  expect(final[0]).toBe(original[0]);
  expect(final[2]).toEqual({ headers: { 'If-Match': 'v2' } });
  const [preserved, added] = (final[1] as ReportInput).lines;
  expect(preserved).toMatchObject({ id: oldLineId, workTypeId: 'other-type', volume: replaced });
  expect(preserved.dailyAssignmentId).toBeUndefined();
  expect(added).toMatchObject({ dailyAssignmentId: 'row', volume: entered });
  expect(added.id).not.toBe(oldLineId);
});

it('после переноса отчёта сохраняет ввод в исходную смену с новыми идентификаторами', async () => {
  const put = mockLostAssignmentCreation(report => ({ ...report, version: 'v2', shift: 'night' }), false);
  mount('own');
  const { fact, hours, save } = await enterAssignmentFact();
  fireEvent.click(save);
  await screen.findByText(/Введённые данные сохранены/);
  fireEvent.change(fact, { target: { value: '66' } });
  fireEvent.click(save);

  await screen.findByText(/смена отчёта изменились/);
  expect(put.mock.calls[1]).toEqual(put.mock.calls[0]);
  expect(save.disabled).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: 'Перечитать отчёт' }));
  await waitFor(() => expect(save.disabled).toBe(false));
  expect(fact.value).toBe('66');
  expect(hours.value).toBe('8');
  fireEvent.click(save);

  await screen.findByText('Отчёт сохранён.');
  const [original, , final] = put.mock.calls;
  expect(final[0]).not.toBe(original[0]);
  expect(final[2]).toEqual({ headers: { 'If-Match': '0' } });
  expect(final[1]).toMatchObject({ shift: 'day', hours: 8, lines: [{ dailyAssignmentId: 'row', volume: 66 }] });
  expect((final[1] as ReportInput).lines[0].id).not.toBe((original[1] as ReportInput).lines[0].id);
});

it.each([false, true])('после отмены удерживает открытый несохранённый факт (остались другие работы: %s)', async otherWork => {
  let cancelled = false;
  const remaining = { ...site, employees: [{ ...site.employees[0], items: [{ ...row, name: 'Обычная работа' }] }] };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (!path.endsWith('/site-report-context'))
      return { data: { items: cancelled ? (otherWork ? [remaining] : []) : [ownExtraSite] } };
    if (cancelled) throw { response: { status: 404 } };
    return { data: { ...ownContext, report: null } };
  });
  vi.mocked(apiClient.put).mockRejectedValue(new Error('Факт не принят'));
  const client = mount('own');
  const { fact, hours, save } = await enterAssignmentFact();
  fireEvent.click(save);
  await screen.findByText(/Введённые данные сохранены/);

  cancelled = true;
  await act(() => client.invalidateQueries({ queryKey: ['work', 'daily-assignments', 'mine'] }));
  await screen.findByText(/Задание больше недоступно для переноса/);
  expect(screen.getByRole('textbox', { name: 'Факт, м' })).toBe(fact);
  expect(fact.value).toBe('65');
  expect(hours.value).toBe('8');
  expect(fact.readOnly).toBe(true);
  expect(screen.queryByRole('button', { name: 'Сохранить факт' })).toBeNull();

  fireEvent.click(screen.getByRole('button', { name: 'Свернуть' }));
  expect(screen.queryByRole('textbox', { name: 'Факт, м' })).toBeNull();
});

it('уточняет, что у монтажника нет заданий только по стройкам', async () => {
  vi.mocked(apiClient.get).mockImplementation(async path => path === '/work/nonproject/assignments/mine'
    ? { data: { date: site.date, items: [{ id: 'outside', name: 'Инвентаризация' }] } }
    : { data: { items: [] } });
  mount('own');
  expect(await screen.findByText('Инвентаризация')).toBeTruthy();
  expect(await screen.findByText('На эту дату нет заданий по стройкам')).toBeTruthy();
});

it('отличает отсутствие связи с сотрудником от пустого списка заданий', async () => {
  vi.mocked(apiClient.get).mockResolvedValue({ data: { reason: 'not-linked', items: [] } });
  mount('own');
  expect(await screen.findByText(/Учётная запись не связана с сотрудником/)).toBeTruthy();
  expect(screen.queryByText('На эту дату нет заданий по стройкам')).toBeNull();
});
