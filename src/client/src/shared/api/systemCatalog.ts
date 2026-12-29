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

export async function refreshCatalogTypeViews(cache: QueryClient) {
  const system = { queryKey: SYSTEM_CATALOG_KEY };
  const definitions: QueryFilters = {
    queryKey: ['document-types'], predicate: query => query.queryKey.length === 2,
  };
  const views = [system, definitions];
  // Инвалидация может переиспользовать первое чтение, начатое до изменения прав или семейства.
  await Promise.all(views.map(view => cache.cancelQueries(view)));
  for (const view of views) cache.removeQueries({ ...view, type: 'inactive' });

  // Активные экраны сохраняют строки и схемы, а очистка ждёт нового подтверждения сервера.
  cache.setQueriesData<SystemCatalog>(system, catalog =>
    catalog && { ...catalog, types: withoutBatchPurge(catalog.types) });
  cache.setQueriesData<DocumentTypeListItem[]>(definitions, types => types && withoutBatchPurge(types));
  return Promise.all(views.map(view => cache.invalidateQueries(view)));
}

function withoutBatchPurge<T extends CatalogType>(types: T[]): T[] {
  return types.map(type => type.canPurgeBatch === false ? type : { ...type, canPurgeBatch: false });
}

export function useSystemCatalog(enabled: boolean) {
  return useQuery({
    queryKey: SYSTEM_CATALOG_KEY,
    enabled,
    queryFn: ({ signal }) => apiClient.get<SystemCatalog>('/common-data/system-catalog', { signal }).then(result => result.data),
  });
}
