// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from './client';
import { useDeleteDocumentInstance, useMoveDocument, useUpdateRequisites } from './documentSets';
import { useQualityMaterials } from './qualityDocs';

vi.mock('./client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn(), delete: vi.fn() } }));
afterEach(() => {
  cleanup();
  vi.resetAllMocks();
});

it.each([true, false])('перечитывает материалы после правки документа-основы (вкладка открыта: %s)', async (open) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const useMaterials = () => useQualityMaterials('child-act', 'unchanged-child-version', true);
  let key = 'прежний артикул | ref';
  vi.mocked(apiClient.get).mockImplementation(async () => ({ data: [{ key }] }));
  vi.mocked(apiClient.put).mockImplementation(async () => {
    key = 'новый артикул | ref';
    return { data: {} };
  });

  const initial = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(initial.result.current.data?.[0].key).toBe('прежний артикул | ref'));
  if (!open) initial.unmount();

  const editor = renderHook(useUpdateRequisites, { wrapper });
  await act(async () => {
    await editor.result.current.mutateAsync({ setId: 'other-set', instanceId: 'base-act', requisites: {} });
  });

  const materials = open ? initial : renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('новый артикул | ref'));
});

it.each(['переноса', 'удаления'])('при повторном открытии реестра исключает материалы после %s документа из CSV', async (action) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const useMaterials = () => useQualityMaterials('registry', 'unchanged-registry-version', true);
  const source = { setId: 'set', instanceId: 'csv-source-act' };
  let rows = [{ key: 'а17 из документа' }];
  vi.mocked(apiClient.get).mockImplementation(async () => ({ data: rows }));
  const removeFromSet = async () => {
    rows = [];
    return { data: {} };
  };
  vi.mocked(apiClient.post).mockImplementation(removeFromSet);
  vi.mocked(apiClient.delete).mockImplementation(removeFromSet);

  const initial = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(initial.result.current.data).toEqual(rows));
  initial.unmount();

  const editor = renderHook(() => ({ move: useMoveDocument(), remove: useDeleteDocumentInstance() }), { wrapper });
  await act(async () => {
    if (action === 'переноса') await editor.result.current.move.mutateAsync({ ...source, targetSetId: 'other-set' });
    else await editor.result.current.remove.mutateAsync(source);
  });

  const reopened = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(reopened.result.current.data).toEqual([]));
  expect(apiClient.get).toHaveBeenCalledTimes(2);
});
