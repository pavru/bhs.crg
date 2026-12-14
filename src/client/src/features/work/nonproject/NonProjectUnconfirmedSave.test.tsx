// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { NonProjectReport, NonProjectSave } from '@/shared/api/nonProjectWork';
import { NonProjectMine } from './NonProjectMine';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

it.each([true, false])('сверяет возврат к исходному вводу после отказа записи, ответ потерян %s', async committed => {
  const base: NonProjectReport = {
    id: 'report', employeeId: 'employee', date: '2026-12-13', shift: 'day', status: 'draft',
    version: 'v1', seq: 1, hours: 2, lines: [{ id: 'original', description: 'Склад' }],
  };
  const officeLine = { id: 'office', description: 'Строка из другой вкладки' };
  let remote = base;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date: base.date, items: [] } };
    if (path.endsWith('/report')) return { data: remote };
    return { data: { items: [remote], cursor: remote.seq, more: false } };
  });
  vi.mocked(apiClient.put).mockImplementationOnce(async (_path, payload) => {
    if (committed) {
      remote = { ...base, ...payload as NonProjectSave, version: 'v2', seq: 2 };
      throw new Error('Ответ потерян');
    }
    remote = { ...base, hours: 4, version: 'v2', seq: 2 };
    throw { response: { status: 400, data: { error: 'Запись отклонена' } } };
  }).mockRejectedValueOnce({ response: { status: 409, data: {
    code: 'version-conflict', existingId: base.id,
  } } }).mockImplementationOnce(async (_path, payload) => {
    remote = { ...base, ...payload as NonProjectSave, version: 'v4', seq: 4 };
    return { data: remote };
  });

  render(<QueryClientProvider client={new QueryClient()}><NonProjectMine date={base.date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть внепроектный отчёт' }));
  const save = screen.getByRole('button', { name: 'Сохранить' });
  const hours = screen.getByLabelText('Часы за смену');
  fireEvent.click(screen.getByRole('button', { name: 'Добавить свою работу' }));
  const line = screen.getAllByRole('textbox', { name: 'Описание работы' }).at(-1)!;
  fireEvent.change(line, { target: { value: 'Временная строка' } });
  fireEvent.change(hours, { target: { value: '3' } });
  fireEvent.click(save);
  await screen.findByText(committed ? 'Ответ потерян' : 'Запись отклонена');

  fireEvent.click(screen.getAllByRole('button', { name: 'Убрать строку' }).at(-1)!);
  fireEvent.change(hours, { target: { value: '2' } });
  remote = { ...remote, lines: [...remote.lines, officeLine], version: 'v3', seq: 3 };
  fireEvent.click(save);
  fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сравнить' }));
  const apply = await screen.findByRole('button', { name: 'Применить к форме' });
  const hoursChoice = screen.queryByRole('checkbox', { name: /Взять введённые часы · 2/ });
  if (committed) {
    expect(hoursChoice).toBeTruthy();
    fireEvent.click(hoursChoice!);
    fireEvent.click(screen.getByRole('checkbox', { name: /Строка удалена.*Временная строка/ }));
  } else {
    expect(hoursChoice).toBeNull();
    expect(screen.queryByRole('checkbox', { name: /Взять из формы · Строка удалена/ })).toBeNull();
  }
  fireEvent.click(apply);
  expect(within(screen.getByRole('region', { name: 'Внепроектные работы' })).queryByDisplayValue('Временная строка')).toBeNull();
  expect(screen.getByDisplayValue(officeLine.description)).toBeTruthy();
  fireEvent.click(save);
  await waitFor(() => expect(apiClient.put).toHaveBeenLastCalledWith('/work/nonproject/reports/report',
    expect.objectContaining({ hours: committed ? 2 : 4, lines: [...base.lines, officeLine] }),
    { headers: { 'If-Match': 'v3' } }));
  const operations = vi.mocked(apiClient.put).mock.calls.map(call => (call[1] as NonProjectSave).changeId);
  expect(new Set(operations).size).toBe(3);
});
