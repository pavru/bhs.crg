// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { MemoryRouter } from 'react-router';
import { apiClient } from '@/shared/api/client';
import type { NonProjectReport } from '@/shared/api/nonProjectWork';
import { NonProjectReview } from './NonProjectReview';
import { ReportComparison } from './ReportComparison';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

function renderReview() {
  const url = '/work-review?tab=nonproject&nonProjectReport=report';
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<MemoryRouter initialEntries={[url]}>
    <QueryClientProvider client={client}><NonProjectReview /></QueryClientProvider>
  </MemoryRouter>);
}

function cardResponse(report: NonProjectReport) {
  return { data: { report, history: { items: [], atClosingVersion: null } } };
}

it.each(['accept', 'return'] as const)('после конфликта решения перечитывает версию и ждёт явного повтора (%s)', async action => {
  const initial: NonProjectReport = { id: 'report', employeeId: 'employee', employeeName: 'Иван', shift: 'day',
    date: '2026-12-13', hours: 2, status: 'submitted', version: 'v1', lines: [] };
  let report = initial;
  let failReread = action === 'return';
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path === '/work/nonproject/reports/report' && config?.params?.includeVersions) {
      if (report.version === 'v2' && failReread) {
        failReread = false;
        throw new Error('Временный отказ чтения');
      }
      return cardResponse(report);
    }
    return { data: { items: [], more: false } };
  });
  vi.mocked(apiClient.post).mockImplementationOnce(async () => {
    report = { ...initial, version: 'v2', hours: 3 };
    throw { response: { status: 409, data: { error: 'Отчёт тем временем изменили.' } } };
  }).mockImplementationOnce(async () => {
    report = { ...report, status: action === 'accept' ? 'accepted' : 'returned' };
    return { data: report };
  });
  renderReview();
  const name = action === 'accept' ? 'Принять отчёт' : 'Вернуть отчёт';
  const comment = 'Уточнить состав';
  if (action === 'return') {
    fireEvent.click(await screen.findByRole('button', { name: 'Вернуть' }));
    fireEvent.change(screen.getByLabelText('Что исправить'), { target: { value: comment } });
  }
  fireEvent.click(await screen.findByRole('button', { name }));
  const reread = await screen.findByRole('button', { name: 'Перечитать отчёт' });
  expect(screen.getByRole<HTMLButtonElement>('button', { name }).disabled).toBe(true);
  expect(vi.mocked(apiClient.post).mock.calls[0][2]?.headers).toEqual({ 'If-Match': 'v1' });
  fireEvent.click(reread);
  if (action === 'return') {
    const retry = await screen.findByRole<HTMLButtonElement>('button', { name: /^Перечитать$/ });
    await waitFor(() => expect(retry.disabled).toBe(false));
    fireEvent.click(retry);
  }
  expect(await screen.findByText('Часы за смену · 3')).toBeTruthy();
  await waitFor(() => expect(screen.getByRole<HTMLButtonElement>('button', { name }).disabled).toBe(false));
  expect(apiClient.post).toHaveBeenCalledTimes(1);
  if (action === 'return') expect(screen.getByDisplayValue(comment)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name }));
  await waitFor(() => expect(apiClient.post).toHaveBeenNthCalledWith(2, '/work/nonproject/reports/report/' + action,
    expect.objectContaining(action === 'return' ? { comment } : {}), { headers: { 'If-Match': 'v2' } }));
});

it('сохраняет единицу задания и оба объёма при сверке новых строк одного вида', async () => {
  const base: NonProjectReport = { id: 'report', employeeId: 'employee', shift: 'day', date: '2026-12-13',
    hours: 2, status: 'draft', version: 'v1', lines: [] };
  const linked = { id: 'linked', workTypeId: 'cable', workTypeName: 'Кабель', unitId: 'm', unitName: 'м',
    dailyAssignmentId: 'task', volume: 5 };
  const standalone = { id: 'standalone', workTypeId: 'cable', workTypeName: 'Кабель', unitId: 'pcs', unitName: 'шт', volume: 3 };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/assignment-links')) return { data: { items: ['task'] } };
    if (path.endsWith('/catalog/work-types')) return { data: { items: [{ id: 'cable', name: 'Кабель', unitId: 'pcs', unitName: 'шт' }] } };
    throw new Error('Неожиданный адрес ' + path);
  });
  const apply = vi.fn();
  render(<QueryClientProvider client={new QueryClient()}>
    <ReportComparison base={base} remote={{ ...base, hours: 3, version: 'v2' }} day={base.date} shift={base.shift}
      lines={[linked, standalone]} hours="2" onApply={apply} />
  </QueryClientProvider>);
  const button = screen.getByRole<HTMLButtonElement>('button', { name: 'Применить к форме' });
  await waitFor(() => expect(button.disabled).toBe(false));
  expect(screen.queryByRole('checkbox', { name: /снять связь с заданием/ })).toBeNull();
  fireEvent.click(button);
  expect(apply).toHaveBeenCalledWith([linked, standalone], '3');
});

it.each([
  { serverLine: 'removed', cancelledAtOpen: true },
  { serverLine: 'detached', cancelledAtOpen: true },
  { serverLine: 'linked', cancelledAtOpen: true },
  { serverLine: 'removed', cancelledAtOpen: false },
  { serverLine: 'removed', cancelledAtOpen: false, active: true, newUnit: true },
  { serverLine: 'removed', cancelledAtOpen: false, active: true, cancelOnSave: true },
  { serverLine: 'removed', cancelledAtOpen: false, active: true, advanceOnLookup: true },
  { serverLine: 'removed', cancelledAtOpen: true, newUnit: true },
  { serverLine: 'detached', cancelledAtOpen: true, newUnit: true },
  { serverLine: 'removed', cancelledAtOpen: true, archived: true },
])('при сверке исправления сохраняет ввод с учётом текущей строки и единицы (%j)', async ({
  serverLine, cancelledAtOpen, newUnit, archived, active, cancelOnSave, advanceOnLookup,
}) => {
  let available = active;
  const fact = { id: 'line', workTypeId: 'cable', workTypeName: 'Кабель', unitId: 'm', unitName: 'м',
    volume: 2, dailyAssignmentId: 'task', assignmentCancelled: cancelledAtOpen };
  const report: NonProjectReport = { id: 'report', employeeId: 'employee', employeeName: 'Иван', shift: 'day', date: '2026-12-13',
    hours: 2, status: 'accepted', periodClosed: true, currentVersion: 1, version: 'v1', lines: [fact] };
  const linked = serverLine === 'linked';
  const keepLink = linked || active;
  const unit = newUnit ? { unitId: 'pcs', unitName: 'шт' } : { unitId: fact.unitId, unitName: fact.unitName };
  const existing = { ...fact, volume: 4, dailyAssignmentId: linked ? fact.dailyAssignmentId : null, assignmentCancelled: linked };
  let remote = { ...report, currentVersion: 2, version: 'v2', lines: serverLine === 'removed' ? [] : [{ ...existing, ...unit }] };
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path === '/work/nonproject/reports/report') return config?.params?.includeVersions
      ? cardResponse(report) : { data: remote };
    if (path.endsWith('/assignment-links')) {
      if (advanceOnLookup && remote.version === 'v2') {
        remote = { ...remote, version: 'v3', currentVersion: 3 };
        throw { response: { status: 409, data: { code: 'version-conflict' } } };
      }
      return { data: { items: available ? ['task'] : [] } };
    }
    if (path.endsWith('/catalog/work-types')) return { data: { items: archived ? [] : [{ id: 'cable', name: 'Кабель', ...unit }] } };
    return { data: { items: [], more: false } };
  });
  vi.mocked(apiClient.post).mockRejectedValueOnce({ response: { status: 409 } });
  if (cancelOnSave) vi.mocked(apiClient.post).mockImplementationOnce(async () => {
    available = false;
    throw { response: { status: 400, data: { code: 'assignment-cancelled', error: 'Задание отменили.' } } };
  });
  vi.mocked(apiClient.post).mockResolvedValueOnce({ data: remote });

  renderReview();
  fireEvent.click(await screen.findByRole('button', { name: 'Исправить отчёт' }));
  fireEvent.change(screen.getByLabelText('Объём (необязательно), м'), { target: { value: '5' } });
  fireEvent.change(screen.getByLabelText('Комментарий к строке'), { target: { value: 'Подтверждённый объём' } });
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
  fireEvent.change(screen.getByLabelText('Причина исправления'), { target: { value: 'Уточнили объём' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить новой версией' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сверить' }));
  if (advanceOnLookup) {
    const reread = await screen.findByRole('button', { name: 'Перечитать отчёт' });
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Применить к форме' }).disabled).toBe(true);
    fireEvent.click(reread);
    await waitFor(() => expect(vi.mocked(apiClient.get).mock.calls.some(([path, config]) =>
      path.endsWith('/assignment-links') && (config?.params as URLSearchParams).get('version') === 'v3')).toBe(true));
  }
  fireEvent.click(await screen.findByRole('checkbox', {
    name: keepLink ? /^Взять из формы ·/ : /Взять из формы без связи/,
  }));
  const apply = screen.getByRole<HTMLButtonElement>('button', { name: 'Применить к форме' });
  if (archived || (newUnit && !active)) {
    expect(apply.disabled).toBe(true);
    fireEvent.click(await screen.findByRole('checkbox', { name: archived
      ? /Сохранить свободное описание и очистить объём/ : /Принять актуальную единицу шт и очистить объём/ }));
  }
  await waitFor(() => expect(apply.disabled).toBe(false));
  fireEvent.click(apply);
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить новой версией' }));
  if (cancelOnSave) {
    fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сверить' }));
    expect(await screen.findByRole('checkbox', { name: /Взять из формы без связи/ })).toBeTruthy();
    const applyAgain = screen.getByRole<HTMLButtonElement>('button', { name: 'Применить к форме' });
    await waitFor(() => expect(applyAgain.disabled).toBe(false));
    fireEvent.click(applyAgain);
    fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
    fireEvent.click(screen.getByRole('button', { name: 'Сохранить новой версией' }));
  }
  await waitFor(() => expect(apiClient.post).toHaveBeenNthCalledWith(cancelOnSave ? 3 : 2, '/work/nonproject/reports/report/correction', {
    reason: 'Уточнили объём', report: expect.objectContaining({ lines: [
      { ...(active && !cancelOnSave ? fact : { ...existing, ...unit }), volume: archived || (newUnit && !active) ? null : 5,
        comment: 'Подтверждённый объём',
        ...(archived ? { description: 'Кабель', workTypeName: null, workTypeId: null, unitName: null, unitId: null } : {}) },
    ] }),
  }, { headers: { 'If-Match': advanceOnLookup ? 'v3' : 'v2' } }));
});
