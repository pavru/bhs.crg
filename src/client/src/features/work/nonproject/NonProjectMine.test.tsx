// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { NonProjectReport } from '@/shared/api/nonProjectWork';
import { NonProjectMine } from './NonProjectMine';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

it('открывает сохранённую строку задания без дубликата и отправляет версию отчёта', async () => {
  const date = '2026-12-13';
  const lines = [{ id: 'existing-line', dailyAssignmentId: 'assignment', description: 'Склад' }];
  const saved = { id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft', hours: 2, version: 'v1', lines } satisfies NonProjectReport;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path.endsWith('/mine')) return { data: { date, items: [
      { id: 'assignment', name: 'Склад', date },
      { id: 'cancelled', name: 'Отменённая работа', date, cancelled: true },
    ] } };
    return { data: { items: [saved], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: { ...saved, version: 'v2' } });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><NonProjectMine date={date} /></QueryClientProvider>);

  const region = await screen.findByRole('region', { name: 'Внепроектные работы' });
  await waitFor(() => expect((within(region).getByRole('button', { name: 'В отчёт' }) as HTMLButtonElement).disabled).toBe(false));
  const open = within(region).getByRole('button', { name: 'В отчёт' });
  fireEvent.click(open);
  fireEvent.click(open);
  expect(within(region).getAllByRole('textbox', { name: 'Описание работы' })).toHaveLength(1);
  expect(within(region).getByText('Задание отменено')).toBeTruthy();
  fireEvent.click(within(region).getByRole('button', { name: /^Сохранить$/ }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(
    '/work/nonproject/reports/report',
    expect.objectContaining({ date, hours: 2, lines }),
    { headers: { 'If-Match': 'v1' } },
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
