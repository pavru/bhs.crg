// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from './client';
import { useCreateNomenclature } from './nomenclatureIntake';
import { useCreateWorkType } from './planningMatches';
import { useQualityMaterials } from './qualityDocs';

vi.mock('./client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));
afterEach(cleanup);

it.each([
  ['/nomenclature', true], ['/nomenclature', false],
  ['/work-types', true], ['/work-types', false],
])('перечитывает ключ CSV после создания через %s (вкладка открыта: %s)', async (door, open) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const useMaterials = () => useQualityMaterials('act', 'unchanged-document-version', true);
  const cardId = 'c3cca4c8-1a01-4212-9845-cf4d0c77b646';
  let key = 'a17 | ';
  vi.mocked(apiClient.get).mockImplementation(async () => ({ data: [{ key }] }));
  vi.mocked(apiClient.post).mockImplementation(async url => {
    expect(url).toBe(door);
    key = `a17 | ${cardId}`;
    return { data: { id: cardId, displayName: 'Новая карточка', data: {} } };
  });

  const editor = renderHook(() => ({ nomenclature: useCreateNomenclature(), workType: useCreateWorkType() }), { wrapper });
  let materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe('a17 | '));
  if (!open) materials.unmount();

  await act(async () => {
    if (door === '/nomenclature') {
      await editor.result.current.nomenclature.mutateAsync({ typeId: 'kind', values: { Наименование: 'Кабель' } });
    } else {
      await editor.result.current.workType.mutateAsync({ code: '01', name: 'Прокладка', unit: { id: 'm', name: 'м' } });
    }
  });
  if (!open) materials = renderHook(useMaterials, { wrapper });
  await waitFor(() => expect(materials.result.current.data?.[0].key).toBe(`a17 | ${cardId}`));
});
