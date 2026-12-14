// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { DailyAssignmentsPage } from './DailyAssignmentsPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

const site = {
  constructionId: 'a', name: 'Маяк', date: '2026-12-07', sections: [], employees: [],
  source: { state: 'not-connected', version: '0', options: [] },
};

function mount(path: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}>
    <DailyAssignmentsPage />
  </MemoryRouter></QueryClientProvider>);
}

it('переключает разделы клавиатурой, сохраняет дату и стройку из ссылки', async () => {
  const user = userEvent.setup();
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/account/access') return { data: { permissions: ['work.assignment.edit', 'work.nonproject.assign'] } };
    if (path.endsWith('/sites/a')) return { data: site };
    if (path.endsWith('/sites')) return { data: { items: [
      { id: 'other', name: 'Другая стройка', today: site.date }, { id: 'a', name: 'Маяк', today: site.date },
    ] } };
    return { data: { date: site.date, items: [] } };
  });
  mount('/work-daily-assignments?site=a&date=2026-12-07&view=nonproject');
  const current = await screen.findByRole('tab', { name: 'Внепроектные задания', selected: true });
  expect(screen.getAllByRole('tab')).toHaveLength(3);
  expect(screen.getByRole('tabpanel', { name: 'Внепроектные задания' }).id).toBe(current.getAttribute('aria-controls'));
  current.focus();
  await user.keyboard('{ArrowLeft}');
  expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Дневные задания' }));
  expect(current.getAttribute('aria-selected')).toBe('true');
  await user.keyboard('{Enter}');
  expect(screen.getByRole('tabpanel', { name: 'Дневные задания' })).toBeTruthy();
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith(
    '/work/daily-assignments/sites/a', expect.objectContaining({ params: { date: site.date } })));
});

it('показывает руководителю только разрешённые вкладки и открывает внепроектные задания', async () => {
  vi.mocked(apiClient.get).mockImplementation(async path => path === '/account/access'
    ? { data: { permissions: ['work.dailyassignment.all', 'work.nonproject.assign'] } }
    : { data: { date: site.date, items: [] } });
  mount('/work-daily-assignments?view=daily');
  expect(await screen.findByRole('tab', { name: 'Дополнительные задания', selected: true })).toBeTruthy();
  expect(screen.queryByRole('tab', { name: 'Дневные задания' })).toBeNull();
  fireEvent.click(screen.getByRole('tab', { name: 'Внепроектные задания' }));
  expect(await screen.findByRole('tabpanel', { name: 'Внепроектные задания' })).toBeTruthy();
});

it('с одним правом выдачи сразу открывает внепроектные задания без запроса строек', async () => {
  vi.mocked(apiClient.get).mockImplementation(async path => path === '/account/access'
    ? { data: { permissions: ['work.nonproject.assign'] } }
    : { data: { date: site.date, items: [] } });
  mount('/work-daily-assignments?view=extra');
  expect(await screen.findByRole('button', { name: 'Выдать задание' })).toBeTruthy();
  expect(screen.queryByRole('tablist')).toBeNull();
  expect(vi.mocked(apiClient.get).mock.calls.map(([url]) => url)).toEqual(['/account/access', '/work/nonproject/assignments']);
});
