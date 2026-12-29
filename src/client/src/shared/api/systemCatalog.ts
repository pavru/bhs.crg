import { useCallback, useSyncExternalStore } from 'react';
import { useQuery, useQueryClient, type QueryClient, type QueryFilters } from '@tanstack/react-query';
import { apiClient } from './client';
import type { DocumentTypeListItem } from './documentTypes';
import type { CommonDataEntry } from './types';

export type CatalogType = Pick<DocumentTypeListItem, 'id' | 'code' | 'name' | 'kind' | 'canPurgeBatch'>;
export type SystemCatalogType = CatalogType & {
  managed: boolean;
  editEditor: string | null;
  deleteEditor: string | null;
  archiveEditor: string | null;
  unarchiveEditor: string | null;
};
export type CatalogTree = { code: string; label: string; createEditor: string | null };
export type CatalogGroup = {
  id: string;
  tree: string;
  treeLabel: string;
  parentId: string | null;
  parentName: string | null;
  path: string[];
  editEditor: string | null;
};

export interface SystemCatalog {
  entries: CommonDataEntry[];
  createTypeIds: string[];
  workTypeRootId: string | null;
  workTypeTypeIds: string[];
  workTypeRecordTypeIds?: string[];
  types: SystemCatalogType[];
  groups: CatalogGroup[];
  trees: CatalogTree[];
}

export const SYSTEM_CATALOG_KEY = ['common-data', 'system-catalog'] as const;

export async function refreshCatalogTypeViews(cache: QueryClient) {
  const system = { queryKey: SYSTEM_CATALOG_KEY };
  const definitions: QueryFilters = {
    queryKey: ['document-types'], predicate: query => query.queryKey.length === 2,
  };
  const views = [system, definitions];
  // Инвалидация может переиспользовать первое чтение, начатое до изменения прав или семейства.
  await Promise.all(views.map(view => cache.cancelQueries(view)));
  for (const view of views) cache.removeQueries({ ...view, type: 'inactive' });

  return Promise.all(views.map(view => cache.invalidateQueries(view)));
}

const ALL_DOCUMENT_TYPES_KEY = ['document-types', 'all'] as const;

export function useCatalogBatchPermission(system: boolean, type: CatalogType | undefined) {
  const cache = useQueryClient();
  const key = system ? SYSTEM_CATALOG_KEY : ALL_DOCUMENT_TYPES_KEY;
  const subscribe = useCallback((notify: () => void) => cache.getQueryCache().subscribe(notify), [cache]);
  const snapshot = () => cache.getQueryState<SystemCatalog | DocumentTypeListItem[]>(key);
  const state = useSyncExternalStore(subscribe, snapshot, snapshot);
  const types = Array.isArray(state?.data) ? state.data : state?.data?.types;
  // Признак инвалидации и права читаем из одного снимка, включая первый рендер после ответа.
  const currentType = types ? types.find(item => item.id === type?.id) : type;
  // Инвалидация остаётся после ошибки чтения и снимается успешным ответом.
  return { enabled: !!currentType && currentType.canPurgeBatch !== false, pending: state?.isInvalidated ?? false };
}

export function useSystemCatalog(enabled: boolean) {
  return useQuery({
    queryKey: SYSTEM_CATALOG_KEY,
    enabled,
    queryFn: ({ signal }) => apiClient.get<SystemCatalog>('/common-data/system-catalog', { signal }).then(result => result.data),
  });
}
