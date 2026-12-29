import { useQuery, type QueryClient, type QueryFilters } from '@tanstack/react-query';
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

export function refreshCatalogTypeViews(cache: QueryClient) {
  const views: QueryFilters[] = [
    { queryKey: SYSTEM_CATALOG_KEY },
    { queryKey: ['document-types'], predicate: query => query.queryKey.length === 2 },
  ];
  return Promise.all(views.map(view => {
    // При возврате в каталог выдача действий должна быть свежей. Открытые редакторы перечитывают её без размонтирования.
    cache.removeQueries({ ...view, type: 'inactive' });
    return cache.invalidateQueries(view);
  }));
}

export function useSystemCatalog(enabled: boolean) {
  return useQuery({
    queryKey: SYSTEM_CATALOG_KEY,
    enabled,
    queryFn: ({ signal }) => apiClient.get<SystemCatalog>('/common-data/system-catalog', { signal }).then(result => result.data),
  });
}
