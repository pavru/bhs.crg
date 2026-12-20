// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from './client';
import { useCreateCommonDataEntry, useDeleteCommonDataEntry, useReturnManyFromArchive, useSetCommonDataArchive } from './commonData';
import { useQualityMaterials } from './qualityDocs';

vi.mock('./client', () => ({ apiClient: { get: vi.fn(), post: vi.fn(), delete: vi.fn() } }));
afterEach(() => {
  cleanup();
  vi.resetAllMocks();
});

it.each([true, false])('обновляет ключ CSV после создания и удаления местной записи (вкладка открыта: %s)', async (open) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const useMaterials = () => useQualityMaterials('act', 'unchanged-document-version', true);
  const systemKey = 'a17 | system-maker';
  const localKey = 'a17 | local-maker';
  let key = systemKey;
  vi.mocked(apiClient.get).mockImplementation(async () => ({ data: [{ key }] }));
  vi.mocked(apiClient.post).mockImplementation(async () => {
    key = localKey;
    return { data: { id: 'local-maker' } };
  });
  vi.mocked(apiClient.delete).mockImplementation(async () => {
    key = systemKey;
    return { data: undefined };
  });

  const editor = renderHook(() => ({ create: useCreateCommonDataEntry(), remove: useDeleteCommonDataEntry() }), { wrapper });
  let materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe(systemKey));
  if (!open) materials.unmount();

  await act(async () => {
    await editor.result.current.create.mutateAsync({
      displayName: 'Завод', compositeTypeId: 'makers', data: '{}', scope: 'Set', scopeId: 'set',
    });
  });
  if (!open) materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe(localKey));
  if (!open) materials.unmount();

  await act(async () => {
    await editor.result.current.remove.mutateAsync({ id: 'local-maker' });
  });
  if (!open) materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe(systemKey));
});

it.each(['одиночный', 'массовый'])('отменяет прежнее чтение после возврата местной записи (%s)', async (mode) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const catalogKey = ['common-data', 'catalog'];
  client.setQueryData(catalogKey, []);
  const systemKey = 'a17 | system-maker';
  const localKey = 'a17 | local-maker';
  let finishPrevious!: (response: { data: { key: string }[] }) => void;
  const previous = new Promise<{ data: { key: string }[] }>(resolve => { finishPrevious = resolve; });
  vi.mocked(apiClient.get).mockReturnValueOnce(previous).mockResolvedValue({ data: [{ key: localKey }] });
  vi.mocked(apiClient.post).mockResolvedValue({ data: { id: 'local-maker', changed: true, archived: false } });

  const materials = renderHook(() => useQualityMaterials('act', 'unchanged-document-version', true), { wrapper });
  const editor = renderHook(() => ({ single: useSetCommonDataArchive(), many: useReturnManyFromArchive() }), { wrapper });
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledTimes(1));
  const signal = vi.mocked(apiClient.get).mock.calls[0][1]?.signal;

  let returned!: Promise<unknown>;
  act(() => {
    returned = mode === 'одиночный'
      ? editor.result.current.single.mutateAsync({ id: 'local-maker', archived: false })
      : editor.result.current.many.mutateAsync(['local-maker']);
  });
  try {
    await waitFor(() => expect(materials.result.current.data?.[0].key).toBe(localKey));
    expect(signal?.aborted).toBe(true);
  } finally {
    await act(async () => {
      finishPrevious({ data: [{ key: systemKey }] });
      await returned;
    });
  }
  expect(materials.result.current.data?.[0].key).toBe(localKey);
  expect(apiClient.get).toHaveBeenCalledTimes(2);
  expect(client.getQueryState(catalogKey)?.isInvalidated).toBe(true);
});
