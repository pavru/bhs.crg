// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { NonProjectReport } from '@/shared/api/nonProjectWork';
import { NonProjectMine } from './NonProjectMine';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

it('сохраняет задание на исходной смене, когда черновик перенесли между чтением отчёта и проверкой связи', async () => {
  const date = '2026-12-13';
  const base: NonProjectReport = { id: 'report', employeeId: 'employee', date, shift: 'day', status: 'draft',
    hours: 2, version: 'v1', lines: [{ id: 'saved-line', description: 'Склад' }] };
  const reread = { ...base, hours: 3, version: 'v2' };
  const moved = { ...reread, date: '2026-12-14', version: 'v3' };
  const task = { id: 'task', date, name: 'Кабель', workTypeId: 'cable', unitId: 'm', unitName: 'м' };
  const reportPath = '/work/nonproject/reports/report';
  const linksPath = reportPath + '/assignment-links';
  let remote = base;

  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path.endsWith('/mine')) return { data: { date, items: [task] } };
    if (path.endsWith('/catalog/work-types')) return { data: { items: [
      { id: 'cable', name: 'Кабель', unitId: 'pcs', unitName: 'шт' },
    ] } };
    if (path === reportPath) return { data: remote };
    if (path === linksPath) {
      remote = moved;
      const seen = (config?.params as URLSearchParams).get('version');
      if (seen && seen !== remote.version) throw { response: { status: 409, data: { code: 'version-conflict' } } };
      return { data: { items: remote.date === task.date ? [task.id] : [] } };
    }
    return { data: { items: [remote], cursor: 1, more: false } };
  });
  vi.mocked(apiClient.put).mockImplementationOnce(async () => {
    remote = reread;
    throw { response: { status: 409, data: { code: 'version-conflict', existingId: base.id } } };
  }).mockImplementationOnce(async (path, body) => ({
    data: { ...body as object, id: path.split('/').pop(), status: 'draft', version: 'v4' },
  }));

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><NonProjectMine date={date} /></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'В отчёт' }));
  fireEvent.change(screen.getByLabelText('Объём (необязательно), м'), { target: { value: '5' } });
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '4' } });
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

  fireEvent.click(await screen.findByRole('button', { name: 'Перечитать и сравнить' }));
  const apply = await screen.findByRole<HTMLButtonElement>('button', { name: 'Применить к форме' });
  expect(await screen.findByText('Отчёт изменился во время проверки заданий. Перечитайте его перед сверкой.')).toBeTruthy();
  expect(apply.disabled).toBe(true);
  expect(vi.mocked(apiClient.get).mock.calls.filter(([path]) => path === linksPath)
    .map(([, config]) => (config?.params as URLSearchParams).get('version'))).toEqual(['v2']);

  fireEvent.click(screen.getByRole('button', { name: 'Перечитать и сравнить' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Оставить ввод на исходной смене' }));
  expect(apiClient.put).toHaveBeenCalledTimes(1);
  expect(screen.getByRole<HTMLInputElement>('spinbutton', { name: 'Объём (необязательно), м' }).value).toBe('5');
  fireEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

  await screen.findByText('Отчёт сохранён.');
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledTimes(2));
  const [path, body, config] = vi.mocked(apiClient.put).mock.calls[1];
  expect(path).not.toBe(reportPath);
  expect(config?.headers?.['If-Match']).toBe('0');
  expect(body).toMatchObject({ date, shift: 'day', hours: 4, lines: expect.arrayContaining([
    expect.objectContaining({ dailyAssignmentId: task.id, unitId: 'm', volume: 5 }),
  ]) });
});
