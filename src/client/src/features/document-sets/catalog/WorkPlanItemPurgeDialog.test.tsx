// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { WorkPlanItemPurgeDialog } from './WorkPlanItemPurgeDialog';

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

it.each([
  { refused: false, resultTitle: 'Позиции перечня удалены' },
  { refused: true, resultTitle: 'Проверка результата удаления' },
])('окно «$resultTitle» предлагает только «Понятно»', async ({ refused, resultTitle }) => {
  const counts = { planItems: 2, constructions: 1, references: 0 };
  const post = vi.spyOn(apiClient, 'post');
  if (refused) post.mockRejectedValueOnce({ response: { status: 403 } });
  else post.mockResolvedValueOnce({ data: counts });
  const onClose = vi.fn();
  const client = new QueryClient();
  render(
    <QueryClientProvider client={client}>
      <WorkPlanItemPurgeDialog id="record" name="Единица"
        initial={{ ...counts, holders: [], untraceable: 0 }} onClose={onClose} />
    </QueryClientProvider>,
  );

  fireEvent.change(screen.getByRole('textbox', { name: 'Число позиций' }), { target: { value: '2' } });
  fireEvent.click(screen.getByRole('button', { name: 'Удалить позиции' }));

  const result = within(await screen.findByRole('dialog', { name: resultTitle }));
  const acknowledge = result.getByRole('button', { name: 'Понятно' });
  expect(result.getAllByRole('button')).toEqual([acknowledge]);
  fireEvent.click(acknowledge);
  expect(onClose).toHaveBeenCalledOnce();
  expect(post).toHaveBeenCalledExactlyOnceWith('/common-data/record/plan-items/purge', { planItems: 2 });
});
