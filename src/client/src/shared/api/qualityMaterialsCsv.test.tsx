// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from './client';
import {
  useCreateDataSetBinding, useDeleteDataSetBinding, useDeleteDataSetFile,
  useUpdateDataSetBinding, useUpdateDataSetFile, useUpdateDataSetSource,
} from './datasets';
import { useQualityMaterials } from './qualityDocs';

vi.mock('./client', () => ({ apiClient: {
  get: vi.fn(), post: vi.fn(), put: vi.fn(), delete: vi.fn(),
} }));
afterEach(() => {
  cleanup();
  vi.resetAllMocks();
});

const csv = { id: 'file', scope: 'Set' as const, scopeId: 'set' };
const binding = { id: 'binding', ownerId: 'act' };
const useMaterials = () => useQualityMaterials('act', 'unchanged-document-version', true);
const material = (key: string) => ({ key, legacyKey: null, materialTypeId: null, label: key, idValues: [key] });

function withCache() {
  const client = new QueryClient({ defaultOptions: { queries: { staleTime: 30_000, retry: false } } });
  return ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}

it.each([true, false])('перечитывает материалы после замены и удаления CSV (вкладка открыта: %s)', async (open) => {
  const wrapper = withCache();
  let rows = [material('прежний артикул')];
  vi.mocked(apiClient.get).mockImplementation(async () => ({ data: rows }));
  vi.mocked(apiClient.put).mockImplementation(async () => {
    rows = [material('новый артикул')];
    return { data: {} };
  });
  vi.mocked(apiClient.delete).mockImplementation(async () => {
    rows = [];
    return { data: undefined };
  });
  const editor = renderHook(() => ({ replace: useUpdateDataSetFile(), remove: useDeleteDataSetFile() }), { wrapper });
  let materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('прежний артикул'));
  if (!open) materials.unmount();

  await act(() => editor.result.current.replace.mutateAsync({
    ...csv, file: new File(['Артикул\nновый артикул'], 'rows.csv', { type: 'text/csv' }),
  }));
  if (!open) materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('новый артикул'));
  if (!open) materials.unmount();

  await act(() => editor.result.current.remove.mutateAsync(csv));
  if (!open) materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data).toEqual([]));
});

it('перечитывает материалы после привязки, правки источника, соответствия и снятия привязки', async () => {
  const wrapper = withCache();
  let rows: ReturnType<typeof material>[] = [];
  vi.mocked(apiClient.get).mockImplementation(async () => ({ data: rows }));
  vi.mocked(apiClient.post).mockImplementation(async () => {
    rows = [material('связанная строка')];
    return { data: binding };
  });
  vi.mocked(apiClient.put).mockImplementation(async path => {
    rows = [material(path === '/datasets/sources/source' ? 'новый источник' : 'новое соответствие')];
    return { data: { fileId: csv.id, id: 'source' } };
  });
  vi.mocked(apiClient.delete).mockImplementation(async () => {
    rows = [];
    return { data: undefined };
  });
  const materials = renderHook(useMaterials, { wrapper });
  const other = renderHook(() => useQualityMaterials('other-act', 'unchanged-document-version', true), { wrapper });
  const editor = renderHook(() => ({
    create: useCreateDataSetBinding(), source: useUpdateDataSetSource(),
    update: useUpdateDataSetBinding(), remove: useDeleteDataSetBinding(),
  }), { wrapper });
  await waitFor(() => expect(materials.result.current.data).toEqual([]));
  await waitFor(() => expect(other.result.current.data).toEqual([]));

  await act(() => editor.result.current.create.mutateAsync({ ownerId: binding.ownerId, sourceId: 'source' }));
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('связанная строка'));
  expect(vi.mocked(apiClient.get).mock.calls.filter(([path]) => path === '/quality-docs/materials/other-act')).toHaveLength(1);
  await act(() => editor.result.current.source.mutateAsync({
    id: 'source', ifMatch: 'version', name: 'CSV', sheetOrPath: 'Новый',
  }));
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('новый источник'));
  await act(() => editor.result.current.update.mutateAsync({ ...binding, mapping: { Код: 'Артикул' } }));
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('новое соответствие'));
  await act(() => editor.result.current.remove.mutateAsync(binding));
  await waitFor(() => expect(materials.result.current.data).toEqual([]));
});

it('после замены CSV отменяет первое чтение и не публикует старый ответ', async () => {
  const wrapper = withCache();
  let finishPrevious!: (response: { data: ReturnType<typeof material>[] }) => void;
  const previous = new Promise<{ data: ReturnType<typeof material>[] }>(resolve => { finishPrevious = resolve; });
  vi.mocked(apiClient.get)
    .mockReturnValueOnce(previous)
    .mockResolvedValue({ data: [material('новый артикул')] });
  vi.mocked(apiClient.put).mockResolvedValue({ data: {} });
  const materials = renderHook(useMaterials, { wrapper });
  const editor = renderHook(useUpdateDataSetFile, { wrapper });
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledTimes(1));
  const signal = vi.mocked(apiClient.get).mock.calls[0][1]?.signal;

  await act(() => editor.result.current.mutateAsync({ ...csv, file: new File([''], 'rows.csv') }));

  expect(signal?.aborted).toBe(true);
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('новый артикул'));
  await act(async () => finishPrevious({ data: [material('прежний артикул')] }));
  expect(materials.result.current.data?.[0].key).toBe('новый артикул');
});
