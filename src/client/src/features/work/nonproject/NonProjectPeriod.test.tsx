// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { NON_PROJECT_KEY, type NonProjectReport } from '@/shared/api/nonProjectWork';
import { NonProjectMine } from './NonProjectMine';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

const report: NonProjectReport = {
  id: 'report', employeeId: 'employee', date: '2026-12-13', shift: 'day', status: 'accepted',
  version: 'v1', hours: 2, lines: [{ id: 'a', description: 'Склад' }], periodClosed: false,
};

async function openReport(saved: NonProjectReport) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date: saved.date, items: [{ id: 'task', name: 'Задание' }] } };
    return { data: { items: [saved], cursor: 1, more: false } };
  });
  render(<QueryClientProvider client={client}><NonProjectMine date={saved.date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Открыть внепроектный отчёт' }));
  return client;
}

function expectReadOnly() {
  for (const name of ['Исправить отчёт', 'Сохранить', 'Подать на приёмку', 'Добавить свою работу', 'Убрать строку',
    'Применить к форме', 'В отчёт']) {
    expect(screen.queryByRole('button', { name })).toBeNull();
  }
  expect(screen.queryByLabelText('Часы за смену')).toBeNull();
  expect(screen.queryByText(/правка после подачи/)).toBeNull();
}

it.each(['accepted', 'submitted', 'returned', 'draft'] as const)(
  'закрытый период оставляет отчёт для чтения (%s)', async status => {
    await openReport({ ...report, status, periodClosed: true });
    expect(screen.getByText(/Период компании закрыт/)).toBeTruthy();
    expect(screen.getByText('Склад')).toBeTruthy();
    expect(screen.getByText('Часы за смену · 2')).toBeTruthy();
    expectReadOnly();
  },
);

it('учитывает закрытие и открытие без смены версии, сохраняя ввод', async () => {
  const client = await openReport(report);
  fireEvent.click(screen.getByRole('button', { name: 'Исправить отчёт' }));
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '3' } });
  act(() => { client.setQueryData([...NON_PROJECT_KEY, 'reports'], [{ ...report, periodClosed: true }]); });
  await screen.findByText(/Период компании закрыт/);
  expectReadOnly();
  expect(screen.getByText(/несохранённый ввод/)).toBeTruthy();
  expect(screen.getByText('Часы за смену · 3')).toBeTruthy();
  act(() => { client.setQueryData([...NON_PROJECT_KEY, 'reports'], [report]); });
  expect(await screen.findByDisplayValue('3')).toBeTruthy();
  expect(apiClient.put).not.toHaveBeenCalled();
});

it('при закрытии во время сохранения сверка не открывает повторную правку', async () => {
  await openReport(report);
  fireEvent.click(screen.getByRole('button', { name: 'Исправить отчёт' }));
  fireEvent.change(screen.getByDisplayValue('Склад'), { target: { value: 'Мой ввод' } });
  vi.mocked(apiClient.put).mockRejectedValueOnce({ response: { status: 409, data: { error: 'Период закрыт' } } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));
  const closed = { ...report, periodClosed: true };
  vi.mocked(apiClient.get).mockImplementation(async path => path.endsWith('/report')
    ? { data: closed } : { data: { items: [closed], cursor: 1, more: false } });
  fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сравнить' }));
  await screen.findByText(/Период компании закрыт/);
  expectReadOnly();
  expect(screen.getByText('Мой ввод')).toBeTruthy();
  expect(apiClient.put).toHaveBeenCalledTimes(1);
});

it.each(['submitted', 'returned', 'draft', 'accepted'] as const)(
  'предупреждает о записи в журнал только после подачи до приёмки (%s)', async status => {
    await openReport({ ...report, status });
    if (status === 'accepted') fireEvent.click(screen.getByRole('button', { name: 'Исправить отчёт' }));
    expect(!!screen.queryByText(/правка после подачи/)).toBe(status === 'submitted');
    expect(screen.getByRole('button', { name: 'Сохранить' })).toBeTruthy();
    expect(apiClient.put).not.toHaveBeenCalled();
  },
);
