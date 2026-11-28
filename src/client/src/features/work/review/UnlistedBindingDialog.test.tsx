// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router';
import type { useUnlistedDetail } from '@/shared/api/workUnlisted';
import { apiClient } from '@/shared/api/client';
import { UnlistedBindingDialog } from './UnlistedBindingDialog';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));
vi.mock('@/shared/ui/Select', () => ({
  Select: ({ label, onValueChange }: { label: string; onValueChange: (value: string) => void }) =>
    <button type="button" onClick={() => onValueChange('site')}>{label}</button>,
  SelectItem: () => null,
}));

const site = { id: 'site', name: 'Стройка', sections: [], timeZoneId: 'Europe/Moscow' };
const header = { id: 'source', employeeId: 'employee', employeeName: 'Монтажник', unlistedSiteName: 'Новый объект',
  shift: 'day' as const, date: '2026-11-16', hours: 8, submittedAt: '2026-11-16T15:00:00Z', version: '1' };
const line = { id: 'line', workTypeId: 'work', variantId: null, volume: 4, unitId: 'unit', sectionId: null,
  location: null, comment: null, photos: [], materials: [{ nomenclatureId: 'cable', note: null }] };
const source = { id: header.id, version: '1', status: 'submitted' as const, hours: 8, note: null, lines: [line] };
const target = { ...source, id: 'target', version: '2', hours: 6, lines: [{ ...line, materials: [{ nomenclatureId: 'tray', note: 'Из запаса' }] }] };
const labels = { workTypes: { work: 'Монтаж' }, workVariants: {}, units: { unit: 'м' }, materials: { cable: 'Кабель', tray: 'Лоток' } };
const detail: NonNullable<ReturnType<typeof useUnlistedDetail>['data']> = { header, report: source, targets: [site], labels };

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(apiClient.get).mockResolvedValue({ data: { source, target, site, labels, hoursDiffer: true } });
});
afterEach(cleanup);

async function openPreview() {
  const close = vi.fn();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><MemoryRouter>
    <UnlistedBindingDialog detail={detail} close={close} done={vi.fn()} />
  </MemoryRouter></QueryClientProvider>);
  const dialog = within(screen.getByRole('dialog', { name: 'Привязать отчёт' }));
  fireEvent.click(dialog.getByRole('button', { name: 'Целевая стройка' }));
  const hours = await dialog.findByRole('radio', { name: '8 ч из отчёта без стройки' });
  return { close, dialog, hours };
}

it('показывает справочные материалы с примечанием и без него и спрашивает о несохранённых часах', async () => {
  const { close, dialog, hours } = await openPreview();
  expect(dialog.getByText('Кабель')).toBeTruthy();
  expect(dialog.getByText('Лоток · Из запаса')).toBeTruthy();
  fireEvent.click(hours);
  fireEvent.click(dialog.getByRole('button', { name: 'Отмена' }));
  const leave = within(await screen.findByRole('alertdialog', { name: 'Закрыть без сохранения?' }));
  expect(close).not.toHaveBeenCalled();
  fireEvent.click(leave.getByRole('button', { name: 'Продолжить редактирование' }));
  expect(hours.getAttribute('aria-checked')).toBe('true');
  fireEvent.click(dialog.getByRole('button', { name: 'Отмена' }));
  fireEvent.click(within(await screen.findByRole('alertdialog', { name: 'Закрыть без сохранения?' }))
    .getByRole('button', { name: 'Закрыть' }));
  expect(close).toHaveBeenCalledOnce();
});

it('выводит отказ подтверждения в закреплённой области окна', async () => {
  vi.mocked(apiClient.post).mockRejectedValue({ response: { status: 409, data: { error: 'Предпросмотр устарел' } } });
  const { dialog, hours } = await openPreview();
  fireEvent.click(hours);
  fireEvent.click(dialog.getByRole('button', { name: 'Подтвердить привязку' }));
  const message = await dialog.findByText('Предпросмотр устарел');
  expect(message.closest('[data-modal-banner]')).not.toBeNull();
  expect(dialog.getByRole('button', { name: 'Обновить предпросмотр' })).toBeTruthy();
});
