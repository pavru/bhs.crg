// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from './client';
import { useUpdateRequisites } from './documentSets';
import { useQualityMaterials } from './qualityDocs';

vi.mock('./client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));
afterEach(cleanup);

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
