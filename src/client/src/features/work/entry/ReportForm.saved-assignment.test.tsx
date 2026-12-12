// @vitest-environment jsdom
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { ReportInput } from '@/shared/api/workReports';
import { backend, button, mount, refusal, report, sites } from './ReportForm.testSupport';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn(), put: vi.fn(), delete: vi.fn() } }));
vi.mock('@/shared/hooks/useAuth', () => ({ useAuth: () => ({ user: { displayName: 'Иванов' } }) }));

it('добавляет обязательный материал к сохранённой работе отменённого задания и подаёт отчёт', async () => {
  const materialsUrl = '/work/daily-assignments/mine/site-reports/r1/lines/l1/materials';
  backend.current = { ...report, hasExtraAssignmentScope: true, lines: [{ ...report.lines[0],
    assignedWorkName: 'Прокладка кабеля', dailyAssignmentId: 'cancelled', photos: [],
  }] };
  const get = vi.mocked(apiClient.get).getMockImplementation()!;
  vi.mocked(apiClient.get).mockImplementation(async (path, config) => {
    if (path === '/work/sites/mine') return { data: { ...sites, items: [] } };
    if (path.endsWith('/site-report-context')) return {
      data: { restricted: true, periodClosed: false, report: backend.current, items: [], kinds: [], savedMaterialLineIds: ['l1'] },
    };
    if (path === materialsUrl) return { data: { items: [{ id: 'm1', name: 'Кабель ВВГ' }], more: false } };
    return get(path, config);
  });
  vi.mocked(apiClient.put).mockImplementation(async (_path, body) => {
    const input = body as ReportInput;
    backend.current = { ...backend.current, version: '2', lines: backend.current.lines.map(line => ({
      ...line, materials: input.lines[0].materials,
    })) };
    return { data: backend.current };
  });
  vi.mocked(apiClient.post)
    .mockRejectedValueOnce(refusal(422, { requiredMissing: [{ line: 1, lineId: 'l1', field: 'materials' }] }))
    .mockImplementationOnce(async () => ({ data: { ...backend.current, status: 'submitted', version: '3' } }));

  Element.prototype.scrollIntoView ??= () => {};
  Element.prototype.hasPointerCapture ??= () => false;
  mount(report.id);
  fireEvent.click(await screen.findByRole('button', { name: 'Подать отчёт' }));
  const materials = await screen.findByRole('combobox', { name: 'Добавить материал' });
  await waitFor(() => expect((materials as HTMLButtonElement).disabled).toBe(false));
  fireEvent.keyDown(materials, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Кабель ВВГ' }));
  fireEvent.click(button('Сохранить'));
  await waitFor(() => expect((button('Подать отчёт') as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button('Подать отчёт'));

  await screen.findByText('Подан');
  expect(apiClient.get).toHaveBeenCalledWith(materialsUrl, expect.anything());
  expect(vi.mocked(apiClient.get).mock.calls.some(([path]) => /\/catalog\/|\/work\/materials\/hint/.test(path))).toBe(false);
  expect(apiClient.put).toHaveBeenCalledWith('/work/reports/r1', expect.objectContaining({
    lines: [expect.objectContaining({ id: 'l1', materials: [{ nomenclatureId: 'm1', note: null }] })],
  }), { headers: { 'If-Match': '1' } });
  expect(apiClient.post).toHaveBeenLastCalledWith('/work/reports/r1/submit', expect.anything(), { headers: { 'If-Match': '2' } });
});
