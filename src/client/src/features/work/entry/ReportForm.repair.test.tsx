// @vitest-environment jsdom
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { backend, button, mount, refusal, report } from './ReportForm.testSupport';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn(), delete: vi.fn() } }));

vi.mock('@/shared/hooks/useAuth', () => ({ useAuth: () => ({ user: { displayName: 'Иванов' } }) }));

const accepted = {
  ...report, status: 'accepted' as const,
  lines: [{ ...report.lines[0], dailyAssignmentId: 'assignment-1' },
    { ...report.lines[0], id: 'l2', volume: 12, photos: [] }],
};

it('исправляет свой принятый отчёт на месте, не меняет ключ и показывает повторную приёмку', async () => {
  backend.current = accepted;
  vi.mocked(apiClient.put).mockResolvedValueOnce({ data: {
    ...accepted, status: 'submitted', version: '2', lines: [accepted.lines[1]],
    marks: [{ code: 'accepted-changed' }],
  } });
  mount('r1');
  fireEvent.click(await screen.findByRole('button', { name: 'Исправить отчёт' }));
  expect(screen.getByText(/вернёт отчёт в приёмку/)).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Подать отчёт' })).toBeNull();
  fireEvent.click(screen.getAllByRole('button', { name: 'Удалить' })[0]);
  const dialog = await screen.findByRole('dialog');
  expect(within(dialog).getByText(/связь и факт задания/)).toBeTruthy();
  fireEvent.click(within(dialog).getByRole('button', { name: 'Удалить строку' }));
  await waitFor(() => expect((button('Сохранить исправление') as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button('Сохранить исправление'));
  await screen.findByText(/Отчёт снова ожидает приёмки/);
  expect(apiClient.put).toHaveBeenCalledExactlyOnceWith('/work/reports/r1',
    expect.objectContaining({ constructionId: accepted.constructionId, date: accepted.date, shift: accepted.shift,
      lines: [expect.objectContaining({ id: 'l2' })] }),
    expect.objectContaining({ headers: { 'If-Match': '1' } }));
});

it('после смены единицы не отправляет пустой объём и допускает намеренный ноль', async () => {
  backend.current = accepted;
  vi.mocked(apiClient.put).mockResolvedValueOnce({ data: {
    ...accepted, status: 'submitted', version: '2',
    lines: [{ ...accepted.lines[0], workTypeId: 'w2', unitId: 'u2', volume: 0 }, accepted.lines[1]],
  } });
  mount('r1');
  fireEvent.click(await screen.findByRole('button', { name: 'Исправить отчёт' }));
  fireEvent.click(button('Изменить строку 1'));
  fireEvent.click(button('Вид работы, строка 1'));
  fireEvent.click(await screen.findByRole('option', { name: 'Монтаж коробки' }));

  const volume = screen.getByRole<HTMLInputElement>('textbox', { name: 'Объём, строка 1' });
  expect(volume.value).toBe('');
  expect(screen.getByText('Строка 1: укажите объём в новой единице.')).toBeTruthy();
  expect((button('Сохранить исправление') as HTMLButtonElement).disabled).toBe(true);
  fireEvent.click(button('Сохранить исправление'));
  expect(apiClient.put).not.toHaveBeenCalled();

  fireEvent.change(volume, { target: { value: '0' } });
  fireEvent.click(button('Сохранить исправление'));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledExactlyOnceWith('/work/reports/r1',
    expect.objectContaining({ lines: [expect.objectContaining({ id: 'l1', unitId: 'u2', volume: 0 }),
      expect.objectContaining({ id: 'l2' })] }),
    expect.objectContaining({ headers: { 'If-Match': '1' } })));
});

it('при 409 оставляет ввод, отключает сохранение и даёт отменить правку', async () => {
  backend.current = accepted;
  vi.mocked(apiClient.put).mockRejectedValueOnce(refusal(409, { error: 'Отчёт тем временем изменили.' }));
  mount('r1');
  fireEvent.click(await screen.findByRole('button', { name: 'Исправить отчёт' }));
  fireEvent.change(screen.getByLabelText('Часы за смену'), { target: { value: '9' } });
  fireEvent.click(button('Сохранить исправление'));
  await screen.findByText(/Ваши изменения остались в форме/);
  expect((screen.getByLabelText('Часы за смену') as HTMLInputElement).value).toBe('9');
  expect((button('Сохранить исправление') as HTMLButtonElement).disabled).toBe(true);
  fireEvent.click(button('Сохранить исправление'));
  expect(apiClient.put).toHaveBeenCalledTimes(1);
  fireEvent.click(button('Выйти из правки'));
  const dialog = await screen.findByRole('dialog');
  fireEvent.click(within(dialog).getByRole('button', { name: 'Выйти без сохранения' }));
  await screen.findByRole('button', { name: 'Исправить отчёт' });
  expect((screen.getByLabelText('Часы за смену') as HTMLInputElement).value).toBe('8');
});

it.each(['closed', 'entry'])('не открывает обычное исправление для %s', async mode => {
  backend.current = { ...accepted, periodClosed: mode === 'closed' };
  mount('r1', mode === 'closed' ? 'own' : 'entry');
  await screen.findByText(mode === 'closed' ? 'Период закрыт.' : 'Принят');
  expect(screen.queryByRole('button', { name: 'Исправить отчёт' })).toBeNull();
});
