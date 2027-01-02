import { useQuery } from '@tanstack/react-query';
import { apiClient } from './client';

export type TransitionCatalog = 'nomenclature' | 'work-types';

export interface TransitionUnitGroup {
  value: string;
  state: 'unique' | 'ambiguous' | 'missing' | 'ambiguous-field' | 'unavailable';
  cards: {
    id: string;
    typeId: string;
    name: string | null;
    version: string;
    archived: boolean;
    field: string;
  }[];
  candidates: { id: string; name: string | null }[];
}

interface CatalogTransition {
  catalog: string;
  rootId: string | null;
  reason: string | null;
  canSelectUnits: boolean;
  version: string;
  schemas: { id: string; name: string; version: string }[];
  groups: TransitionUnitGroup[];
}

export function useCoreCatalogTransition(catalog: TransitionCatalog, canReadUnits: boolean) {
  return useQuery({
    queryKey: ['core-catalog-transition', catalog, canReadUnits],
    queryFn: ({ signal }) => apiClient
      .get<CatalogTransition>('/document-types/core-catalog-transition/' + catalog, { signal })
      .then(({ data }) => data),
    staleTime: 0,
    gcTime: 0,
    refetchOnMount: 'always',
    retry: false,
  });
}
