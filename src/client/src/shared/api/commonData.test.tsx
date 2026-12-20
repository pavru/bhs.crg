// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from './client';
import { useCreateCommonDataEntry, useDeleteCommonDataEntry } from './commonData';
import { useQualityMaterials } from './qualityDocs';

vi.mock('./client', () => ({ apiClient: { get: vi.fn(), post: vi.fn(), delete: vi.fn() } }));
afterEach(cleanup);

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
