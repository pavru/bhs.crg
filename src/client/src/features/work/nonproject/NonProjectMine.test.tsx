// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { NON_PROJECT_KEY, type NonProjectReport } from '@/shared/api/nonProjectWork';
import { ReportComparison } from './ReportComparison';
import { NonProjectMine } from './NonProjectMine';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

it('не записывает и не подаёт отчёт на старую дату при ошибке ввода', async () => {
  const date = '2026-09-01';
  const saved = { id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft', hours: 2,
    version: 'v1', lines: [{ id: 'a', description: 'Склад' }] } satisfies NonProjectReport;
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/mine')
    ? { data: { date, items: [] } } : { data: { items: [saved], cursor: 1, more: false } });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine reportsOnly /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть внепроектный отчёт' }));
  const day = within(screen.getByRole('group', { name: /Дата начала смены/ })).getByPlaceholderText(/^(ДД|DD)$/);
  const buttons = ['Сохранить', 'Подать на приёмку'].map(name => screen.getByRole<HTMLButtonElement>('button', { name }));
  expect(buttons.every(button => !button.disabled)).toBe(true);
  fireEvent.focus(day);
  for (const value of ['3', '31']) {
    fireEvent.change(day, { target: { value } });
    for (const button of buttons) {
      expect(button.disabled).toBe(true);
      fireEvent.click(button);
    }
  }
  expect(apiClient.put).not.toHaveBeenCalled();
  expect(apiClient.post).not.toHaveBeenCalled();
  fireEvent.change(day, { target: { value: '01' } });
  expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Сохранить' }).disabled).toBe(false);
});

it.each([false, true])('сверяет объём по новой строке задания после отвязки в Field (повтор %s)', compareAll => {
  const line = { id: 'a', workTypeId: 'type', unitId: 'm', dailyAssignmentId: 'task', volume: 1 };
  const base = { id: 'r', employeeId: 'e', date: '2026-09-01', shift: 'day', status: 'draft', hours: 2,
    version: 'v1', lines: [line] } satisfies NonProjectReport;
  const independent = { id: 'a', description: 'Склад' };
  const moved = { ...line, id: 'b', volume: 2 };
  const remote = { ...base, version: 'v2', lines: [independent, moved] };
  const apply = vi.fn();
  render(<QueryClientProvider client={new QueryClient()}>
    <ReportComparison remote={remote} base={base} day={base.date} shift="day" compareAll={compareAll}
      lines={[{ ...line, volume: 3 }]} hours="2" onApply={apply} />
  </QueryClientProvider>);
  fireEvent.click(screen.getByRole('checkbox', { name: /Взять из формы/ }));
  fireEvent.click(screen.getByRole('button', { name: 'Применить к форме' }));
  expect(apply).toHaveBeenCalledWith([independent, { ...moved, volume: 3 }], '2');
});

it('открывает сохранённую строку задания без дубликата и отправляет версию отчёта', async () => {
  const date = '2026-12-13';
  const lines = [{ id: 'existing-line', dailyAssignmentId: 'assignment', description: 'Склад' }];
  const saved = { id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft', hours: 2, seq: 1, version: 'v1', lines } satisfies NonProjectReport;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date, items: [
      { id: 'assignment', name: 'Склад', date },
      { id: 'cancelled', name: 'Отменённая работа', date, cancelled: true },
    ] } };
    return { data: { items: [saved], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: { ...saved, seq: 2, version: 'v2' } });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><NonProjectMine date={date} /></QueryClientProvider>);

  const region = await screen.findByRole('region', { name: 'Внепроектные работы' });
  await waitFor(() => expect((within(region).getByRole('button', { name: 'В отчёт' }) as HTMLButtonElement).disabled).toBe(false));
  const open = within(region).getByRole('button', { name: 'В отчёт' });
  fireEvent.click(open);
  fireEvent.click(open);
  expect(within(region).getAllByRole('textbox', { name: 'Описание работы' })).toHaveLength(1);
  expect(within(region).getByText('Задание отменено')).toBeTruthy();
  const description = within(region).getByRole('textbox', { name: 'Описание работы' });
  fireEvent.change(description, { target: { value: 'Инвентаризация' } });
  expect(within(region).getByText('После сохранения работа потеряет связь с заданием.')).toBeTruthy();
  fireEvent.change(description, { target: { value: 'Склад' } });
  expect(within(region).queryByText('После сохранения работа потеряет связь с заданием.')).toBeNull();
  fireEvent.click(within(region).getByRole('button', { name: /^Сохранить$/ }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    '/work/nonproject/reports/report',
    expect.objectContaining({ date, hours: 2, lines }),
    { headers: { 'If-Match': 'v1' } },
  ));

  const changed = { ...lines[0], description: 'Инвентаризация', dailyAssignmentId: null };
  vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { ...saved, lines: [changed], version: 'v3' } });
  const save = within(region).getByRole<HTMLButtonElement>('button', { name: /^Сохранить$/ });
  await waitFor(() => expect(save.disabled).toBe(false));
  fireEvent.change(description, { target: { value: changed.description } });
  expect(within(region).getByText('После сохранения работа потеряет связь с заданием.')).toBeTruthy();
  fireEvent.click(save);
  await waitFor(() => expect(apiClient.put).toHaveBeenNthCalledWith(
    2, '/work/nonproject/reports/report',
    expect.objectContaining({ lines: [changed] }),
    { headers: { 'If-Match': 'v2' } },
  ));
});

it.each([false, true])('при возврате к выданному виду сохраняет исходную единицу и связь (строка сохранена %s)', async stored => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.scrollIntoView ??= () => undefined;
  const date = '2026-12-13';
  const work = { workTypeId: 'cable', workTypeName: 'Кабель', unitId: 'm', unitName: 'м', dailyAssignmentId: 'task' };
  const saved = { id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft', hours: 2,
    version: 'v1', lines: [{ id: 'old-line', ...work, volume: 12 }] } satisfies NonProjectReport;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date, items: [
      { id: 'task', date, name: 'Кабель', ...work, cancelled: stored },
    ] } };
    if (path.endsWith('/work-types')) return { data: { items: [
      { id: 'cable', name: 'Кабель', unitId: 'pcs', unitName: 'шт' },
      { id: 'tray', name: 'Лоток', unitId: 'set', unitName: 'компл' },
    ] } };
    return { data: { items: stored ? [saved] : [], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: { ...saved, version: 'v2' } });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine date={date} /></QueryClientProvider>);

  const open = await screen.findByRole<HTMLButtonElement>('button', { name: stored ? 'Открыть внепроектный отчёт' : 'В отчёт' });
  await waitFor(() => expect(open.disabled).toBe(false));
  fireEvent.click(open);
  const choice = screen.getByRole('combobox', { name: 'Вид работы' });
  fireEvent.keyDown(choice, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Лоток · компл' }));
  expect(screen.getByText('После сохранения работа потеряет связь с заданием.')).toBeTruthy();

  fireEvent.keyDown(choice, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Кабель · м' }));
  expect(screen.queryByText('После сохранения работа потеряет связь с заданием.')).toBeNull();
  fireEvent.change(screen.getByRole('spinbutton', { name: 'Объём (необязательно), м' }), { target: { value: '5' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    stored ? '/work/nonproject/reports/report' : expect.stringMatching(/^\/work\/nonproject\/reports\//),
    expect.objectContaining({ lines: [expect.objectContaining({
      ...(stored ? { id: 'old-line' } : {}), workTypeId: 'cable', unitId: 'm', dailyAssignmentId: 'task', volume: 5,
    })] }),
    { headers: { 'If-Match': stored ? 'v1' : '0' } },
  ));
});

it.each([false, true])('обновляет возвращённый отчёт с учётом локальных правок (правки %s)', async dirty => {
  const date = '2026-12-13';
  const base: NonProjectReport = {
    id: 'report', employeeId: 'employee', date, shift: 'day', status: 'submitted', hours: 2,
    version: 'v1', seq: 1, lines: [{ id: 'line', description: 'Склад' }],
  };
  const returned: NonProjectReport = {
    ...base, status: 'returned', version: 'v2', seq: 2, returnComment: 'Уточните время', hours: 3,
  };
  const client = new QueryClient();
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/mine')
    ? { data: { date, items: [] } } : { data: { items: [base], cursor: 1, more: false } });
  render(<QueryClientProvider client={client}><NonProjectMine reportsOnly /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'день · Подан' }));
  if (dirty) fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '4' } });
  act(() => { client.setQueryData([...NON_PROJECT_KEY, 'reports'], [returned]); });
  fireEvent.click(await screen.findByRole('button', { name: 'день · Возвращён' }));
  if (!dirty) {
    expect(screen.getByText('Уточните время')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Подать на приёмку' })).toBeTruthy();
  }
  expect(screen.getByDisplayValue(dirty ? '4' : '3')).toBeTruthy();
  vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: { error: 'Конфликт' } } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    '/work/nonproject/reports/report', expect.objectContaining({ hours: dirty ? 4 : 3 }),
    { headers: { 'If-Match': dirty ? 'v1' : 'v2' } },
  ));
});

it('показывает новое задание в принятом отчёте только после запуска исправления', async () => {
  const date = '2026-12-13';
  const saved = {
    id: 'report', employeeId: 'employee', date, shift: 'day', status: 'accepted', hours: 2, version: 'v1',
    lines: [{ id: 'existing', description: 'Принятая работа' }],
  } satisfies NonProjectReport;
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/mine')
    ? { data: { date, items: [{ id: 'new', name: 'Новое задание', date }] } }
    : { data: { items: [saved], cursor: 1, more: false } });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><NonProjectMine date={date} /></QueryClientProvider>);

  await waitFor(() => expect((screen.getByRole('button', { name: 'В отчёт' }) as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(screen.getByRole('button', { name: 'В отчёт' }));
  expect(screen.getAllByText('Новое задание')).toHaveLength(1);
  expect(screen.getByText('Принятая работа')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Исправить отчёт' }));
  expect(screen.getAllByText('Новое задание')).toHaveLength(2);
  expect(screen.getByDisplayValue('Новое задание')).toBeTruthy();
});

it('переносит два задания в одну смену и повторно добавляет убранную строку', async () => {
  const date = '2026-12-13';
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/mine')
    ? { data: { date, items: [{ id: 'a', name: 'Склад', date }, { id: 'b', name: 'Ремонт', date }] } }
    : { data: { items: [], cursor: 0, more: false } });
  const client = new QueryClient();
  render(<QueryClientProvider client={client}><NonProjectMine date={date} /></QueryClientProvider>);
  const buttons = await screen.findAllByRole<HTMLButtonElement>('button', { name: 'В отчёт' });
  await waitFor(() => expect(buttons[0].disabled).toBe(false));
  fireEvent.click(buttons[0]);
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '3' } });
  fireEvent.change(screen.getByDisplayValue('Склад'), { target: { value: 'Сортировка' } });
  fireEvent.click(buttons[1]);
  expect(screen.getByDisplayValue('3')).toBeTruthy();
  expect(screen.getByDisplayValue('Сортировка')).toBeTruthy();
  expect(screen.getByDisplayValue('Ремонт')).toBeTruthy();
  expect(screen.getByText('После сохранения работа потеряет связь с заданием.')).toBeTruthy();
  fireEvent.click(screen.getAllByRole('button', { name: 'Убрать строку' })[1]);
  fireEvent.click(buttons[1]);
  fireEvent.click(buttons[1]);
  expect(screen.getAllByDisplayValue('Ремонт')).toHaveLength(1);
  expect(screen.getByDisplayValue('Сортировка')).toBeTruthy();
});

async function openNewReport() {
  const date = '2026-09-01';
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/mine')
    ? { data: { date, items: [] } } : { data: { items: [], cursor: 0, more: false } });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine date={date} reportsOnly /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Создать внепроектный отчёт' }));
  fireEvent.click(screen.getByRole('button', { name: 'Добавить свою работу' }));
  fireEvent.change(screen.getByRole('textbox', { name: 'Описание работы' }), { target: { value: 'Склад' } });
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '2' } });
  return {
    save: screen.getByRole<HTMLButtonElement>('button', { name: 'Сохранить' }),
    submit: screen.getByRole<HTMLButtonElement>('button', { name: 'Подать на приёмку' }),
  };
}

it.each([{ error: 'Период закрыт' }, { code: 'directory-missing', error: 'Справочник недоступен' }])(
  'разрешает повтор первой записи после отказа «$error» без потери ввода', async data => {
    const { save, submit } = await openNewReport();
    vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data } })
      .mockImplementationOnce(async (url, body) => ({ data: { ...body as object, id: url.split('/').pop(),
        status: 'draft', version: 'v1' } }));
    fireEvent.click(save);
    await screen.findByText(data.error);
    expect(screen.queryByRole('button', { name: 'Перечитать и сравнить' })).toBeNull();
    expect(save.disabled).toBe(false);
    expect(submit.disabled).toBe(false);
    expect(screen.getByDisplayValue('Склад')).toBeTruthy();
    expect(screen.getByDisplayValue('2')).toBeTruthy();
    fireEvent.click(save);
    await screen.findByText('Отчёт сохранён.');
    expect(vi.mocked(apiClient.put).mock.calls[1]).toEqual(vi.mocked(apiClient.put).mock.calls[0]);
  },
);

it('после потери ответа создания сверяет изменённые часы и удалённую строку с тем же отчётом', async () => {
  const { save } = await openNewReport();
  vi.mocked(apiClient.put).mockRejectedValueOnce(new Error('Связь потеряна'));
  fireEvent.click(save);
  await screen.findByText('Связь потеряна');
  const [path, first] = vi.mocked(apiClient.put).mock.calls[0];
  const id = path.split('/').pop();
  const remote = { ...first as object, id, status: 'draft', version: 'v1' };
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '3' } });
  fireEvent.click(screen.getByRole('button', { name: 'Убрать строку' }));
  vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: {
    code: 'version-conflict', existingId: id, error: 'Версия изменилась',
  } } });
  fireEvent.click(save);
  const compare = await screen.findByRole('button', { name: 'Перечитать и сравнить' });
  expect(save.disabled).toBe(true);
  expect(apiClient.put).toHaveBeenLastCalledWith(path, expect.objectContaining({ hours: 3, lines: [] }),
    { headers: { 'If-Match': '0' } });
  vi.mocked(apiClient.get).mockResolvedValueOnce({ data: remote });
  fireEvent.click(compare);
  fireEvent.click(await screen.findByRole('checkbox', { name: /Взять введённые часы · 3/ }));
  expect(apiClient.get).toHaveBeenLastCalledWith(path);
  expect(screen.getByRole('checkbox', { name: /Взять из формы · Строка удалена/ })).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Применить к форме' }));
  expect(apiClient.put).toHaveBeenCalledTimes(2);
  expect(screen.getByDisplayValue('Склад')).toBeTruthy();
  vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { ...remote, hours: 3, version: 'v2' } });
  fireEvent.click(save);
  await screen.findByText('Отчёт сохранён.');
  expect(apiClient.put).toHaveBeenLastCalledWith(path,
    expect.objectContaining({ hours: 3, lines: [expect.objectContaining({ description: 'Склад' })] }),
    { headers: { 'If-Match': 'v1' } });
});

it.each(['занятая смена', 'подача сразу после создания'])('сверяет с существующим отчётом — %s', async reason => {
  const { save, submit } = await openNewReport();
  const id = 'server-id';
  const failure = { response: { status: 409, data: { error: 'Конфликт', existingId: id } } };
  if (reason === 'занятая смена') {
    vi.mocked(apiClient.put).mockRejectedValueOnce(failure);
    fireEvent.click(save);
  } else {
    vi.mocked(apiClient.put).mockImplementationOnce(async (_, body) => ({
      data: { ...body as object, id, status: 'draft', version: 'v1' },
    }));
    vi.mocked(apiClient.post).mockRejectedValueOnce({ response: { status: 409, data: { error: 'Версия изменилась' } } });
    fireEvent.click(submit);
  }
  const compare = await screen.findByRole('button', { name: 'Перечитать и сравнить' });
  expect(save.disabled).toBe(true);
  vi.mocked(apiClient.get).mockResolvedValueOnce({ data: {
    id, version: 'v2', date: '2026-09-01', shift: 'day', status: 'draft', lines: [],
  } });
  fireEvent.click(compare);
  await screen.findByRole('button', { name: 'Применить к форме' });
  expect(vi.mocked(apiClient.get).mock.calls.at(-1)?.[0]).toBe('/work/nonproject/reports/' + id);
  if (reason === 'подача сразу после создания') {
    fireEvent.click(screen.getByRole('checkbox', { name: /Взять введённые часы/ }));
    fireEvent.click(screen.getByRole('checkbox', { name: /Взять из формы · Склад/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Применить к форме' }));
    expect(screen.getByDisplayValue('Склад')).toBeTruthy();
    expect(screen.getByDisplayValue('2')).toBeTruthy();
    vi.mocked(apiClient.put).mockImplementationOnce(async (_, body) => ({
      data: { ...body as object, id, status: 'draft', version: 'v3' },
    }));
    fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));
    await screen.findByText('Отчёт сохранён.');
    expect(apiClient.put).toHaveBeenLastCalledWith('/work/nonproject/reports/' + id,
      expect.objectContaining({ hours: 2, lines: [expect.objectContaining({ description: 'Склад' })] }),
      { headers: { 'If-Match': 'v2' } });
  }
});

it('после 409 сохраняет правку и серверную строку только после сверки с текущей версией', async () => {
  const date = '2026-12-13';
  const base = {
    id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft', hours: 2, version: 'v1',
    lines: [{ id: 'existing', description: 'Склад' }],
  } satisfies NonProjectReport;
  const remote = { ...base, hours: 4, version: 'v2', lines: [...base.lines, { id: 'web', description: 'Ремонт' }] };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date, items: [] } };
    if (path.endsWith('/report')) return { data: remote };
    return { data: { items: [base], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: { error: 'Версия изменилась' } } })
    .mockResolvedValueOnce({ data: { ...remote, version: 'v3' } });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine date={date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть внепроектный отчёт' }));
  fireEvent.change(screen.getByDisplayValue('Склад'), { target: { value: 'Моя правка' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сравнить' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Применить к форме' }));
  expect(apiClient.put).toHaveBeenCalledTimes(1);
  expect(screen.getByDisplayValue('Моя правка')).toBeTruthy();
  expect(screen.getByDisplayValue('Ремонт')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenNthCalledWith(2, '/work/nonproject/reports/report',
    expect.objectContaining({ hours: 4, lines: [{ id: 'existing', description: 'Моя правка' }, remote.lines[1]] }),
    { headers: { 'If-Match': 'v2' } }));
});

it('после потери ответа сверяет новую редакцию до подачи, сохраняя исходные часы и строки', async () => {
  const date = '2026-12-13';
  const base = {
    id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft', hours: 2, version: 'v1',
    lines: [{ id: 'existing', description: 'Склад' }],
  } satisfies NonProjectReport;
  const remote = { ...base, hours: 4, version: 'v3', lines: [{ id: 'existing', description: 'Из Field' }] };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date, items: [] } };
    if (path.endsWith('/report')) return { data: remote };
    return { data: { items: [base], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockRejectedValueOnce(new Error('Связь потеряна'))
    .mockResolvedValueOnce({ data: { ...remote, replayed: true, appliedVersion: 'v2' } })
    .mockResolvedValueOnce({ data: { ...remote, hours: 2, version: 'v4' } });
  vi.mocked(apiClient.post).mockResolvedValue({ data: { ...remote, hours: 2, status: 'submitted', version: 'v5' } });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine date={date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть внепроектный отчёт' }));
  const submit = screen.getByRole('button', { name: 'Подать на приёмку' });
  fireEvent.click(submit);
  await screen.findByText('Связь потеряна');
  fireEvent.click(submit);
  const compare = await screen.findByRole('button', { name: 'Перечитать и сравнить' });
  expect(vi.mocked(apiClient.put).mock.calls[1][1]).toEqual(vi.mocked(apiClient.put).mock.calls[0][1]);
  expect(apiClient.post).not.toHaveBeenCalled();
  expect(screen.getByDisplayValue('2')).toBeTruthy();
  expect(screen.getByDisplayValue('Склад')).toBeTruthy();
  fireEvent.click(compare);
  fireEvent.click(await screen.findByRole('checkbox', { name: /Взять введённые часы/ }));
  fireEvent.click(screen.getByRole('button', { name: 'Применить к форме' }));
  expect(screen.getByDisplayValue('Из Field')).toBeTruthy();
  expect(apiClient.post).not.toHaveBeenCalled();
  fireEvent.click(submit);
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith(
    '/work/nonproject/reports/report/submit', expect.anything(), { headers: { 'If-Match': 'v4' } },
  ));
  expect(apiClient.put).toHaveBeenLastCalledWith('/work/nonproject/reports/report',
    expect.objectContaining({ hours: 2, lines: remote.lines }), { headers: { 'If-Match': 'v3' } });
});

it.each([false, true])('после отмены задания восстанавливает запись с потерянным ответом, правка %s', async edited => {
  const date = '2026-12-13';
  const assignment = { id: 'a', name: 'Кабель', workTypeId: 'type', unitId: 'm', date };
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  let cancelled = false;
  let remote: NonProjectReport | undefined;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date, items: [{ ...assignment, cancelled }] } };
    if (path.endsWith('/work-types')) return { data: { items: [] } };
    if (remote && path.endsWith('/' + remote.id)) return { data: remote };
    return { data: { items: remote ? [remote] : [], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockImplementationOnce(async (path, body) => {
    remote = { ...body as NonProjectReport, id: path.split('/').pop()!, status: 'draft', version: 'v1', seq: 1 };
    throw new Error('Связь потеряна');
  });
  render(<QueryClientProvider client={client}><NonProjectMine date={date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'В отчёт' }));
  const volume = screen.getByLabelText('Объём (необязательно)');
  fireEvent.change(volume, { target: { value: '1' } });
  const save = screen.getByRole('button', { name: 'Сохранить' });
  fireEvent.click(save);
  await screen.findByText('Связь потеряна');
  if (edited) fireEvent.change(volume, { target: { value: '2' } });
  cancelled = true;
  await act(async () => { await client.invalidateQueries({ queryKey: NON_PROJECT_KEY }); });
  await screen.findByText('Задание отменено');
  expect(screen.queryByRole('button', { name: 'В отчёт' })).toBeNull();
  if (edited) {
    vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: {
      code: 'version-conflict', existingId: remote!.id,
    } } });
    fireEvent.click(save);
    fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сравнить' }));
    fireEvent.click(await screen.findByRole('checkbox', { name: /Взять из формы/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Применить к форме' }));
    vi.mocked(apiClient.put).mockImplementationOnce(async (_, body) => {
      remote = { ...remote!, ...body as NonProjectReport, version: 'v2', seq: 2 };
      return { data: remote };
    });
    fireEvent.click(save);
    await screen.findByText('Отчёт сохранён.');
    expect(apiClient.put).toHaveBeenLastCalledWith('/work/nonproject/reports/' + remote!.id,
      expect.objectContaining({ lines: [expect.objectContaining({ dailyAssignmentId: 'a', volume: 2 })] }),
      { headers: { 'If-Match': 'v1' } });
  } else {
    vi.mocked(apiClient.put).mockResolvedValueOnce({ data: { ...remote, replayed: true, appliedVersion: 'v1' } });
    fireEvent.click(save);
    await screen.findByText('Отчёт сохранён.');
    expect(vi.mocked(apiClient.put).mock.calls[1]).toEqual(vi.mocked(apiClient.put).mock.calls[0]);
  }
});

it('оставляет ввод на исходной смене с новыми id после переноса серверного отчёта', async () => {
  const date = '2026-12-13';
  const base = { id: 'old', date, shift: 'day', hours: 2, status: 'draft', version: 'v1',
    lines: [{ id: 'old-line', description: 'Склад' }] };
  const moved = { ...base, shift: 'night', version: 'v2' };
  let transferred = false;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date, items: [] } };
    if (path.endsWith('/old')) return { data: moved };
    return { data: { items: [transferred ? moved : base], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: { existingId: 'old' } } })
    .mockImplementationOnce(async (path, body) => ({ data: { ...body as object, id: path.split('/').pop(),
      status: 'draft', version: 'v3' } }));
  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine date={date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть внепроектный отчёт' }));
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '3' } });
  transferred = true;
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сравнить' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Оставить ввод на исходной смене' }));
  expect(apiClient.put).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));
  await screen.findByText('Отчёт сохранён.');
  const [path, body, config] = vi.mocked(apiClient.put).mock.calls[1];
  expect(path).not.toBe('/work/nonproject/reports/old');
  expect(body).toMatchObject({ date, shift: 'day', hours: 3, lines: [{ id: expect.not.stringMatching(/^old-line$/), description: 'Склад' }] });
  expect(config?.headers?.['If-Match']).toBe('0');
});

it('при совпадении версии повтора подаёт именно подтверждённый отчёт', async () => {
  const date = '2026-12-13';
  const saved = {
    id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft', hours: 2, version: 'v1',
    lines: [{ id: 'existing', description: 'Склад' }],
  } satisfies NonProjectReport;
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/mine')
    ? { data: { date, items: [] } } : { data: { items: [saved], cursor: 1, more: false } });
  vi.mocked(apiClient.put).mockResolvedValue({ data: { ...saved, replayed: true, appliedVersion: 'v2', version: 'v2' } });
  vi.mocked(apiClient.post).mockResolvedValue({ data: { ...saved, status: 'submitted', version: 'v3' } });
  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine date={date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть внепроектный отчёт' }));
  fireEvent.click(screen.getByRole('button', { name: 'Подать на приёмку' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith(
    '/work/nonproject/reports/report/submit', expect.anything(), { headers: { 'If-Match': 'v2' } },
  ));
});
