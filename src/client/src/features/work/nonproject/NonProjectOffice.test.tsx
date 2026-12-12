// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { NonProjectOffice } from './NonProjectOffice';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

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
