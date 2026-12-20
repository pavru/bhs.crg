// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from './client';
import { useActiveJobs } from './jobs';
import { useQualityMaterials } from './qualityDocs';

vi.mock('./client', () => ({ apiClient: { get: vi.fn() } }));
afterEach(cleanup);

function OpenMaterials() {
  const jobs = useActiveJobs();
  const materials = useQualityMaterials('document-id', 'unchanged-version', true);
  return <>
    {jobs.map(job => <span key={job.id}>{job.title}</span>)}
    {materials.data?.map(row => <span key={row.key}>{row.label}</span>)}
  </>;
}

it('перечитывает материалы открытой вкладки после завершения перераспознавания', async () => {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  let material = { key: 'old', legacyKey: null, label: 'Прежний материал', idValues: ['old'] };
  vi.mocked(apiClient.get).mockImplementation(async path => ({
    data: path === '/jobs/active'
      ? [{ id: 'recognition', title: 'Перераспознавание', kind: 'RecognizeDocument' }]
      : [material],
  }));
  render(<QueryClientProvider client={qc}><OpenMaterials /></QueryClientProvider>);
  await screen.findByText('Перераспознавание');
  await screen.findByText('Прежний материал');

  material = { key: 'new', legacyKey: null, label: 'Распознанный материал', idValues: ['new'] };
  await act(async () => {
    qc.setQueryData(['jobs', 'active'], []);
  });

  await screen.findByText('Распознанный материал');
  expect(screen.queryByText('Прежний материал')).toBeNull();
});
