import { useQuery } from '@tanstack/react-query';
import { apiClient } from './client';

export type TransitionCatalog = 'nomenclature' | 'work-types';
export type TransitionDecisionInput = { value: string; unitId: string | null };
export type TransitionDecision = TransitionDecisionInput & { cardId: string; field: string };
export type TransitionDecisionCommand = { operationId: string; decisions: TransitionDecisionInput[] };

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

export interface CatalogTransition {
  catalog: string;
  rootId: string | null;
  reason: string | null;
  canSelectUnits: boolean;
  version: string;
  schemas: { id: string; name: string; version: string }[];
  groups: TransitionUnitGroup[];
  decisions?: TransitionDecision[];
}

const path = (catalog: TransitionCatalog) => '/document-types/core-catalog-transition/' + catalog;

export function saveTransitionDecisions(catalog: TransitionCatalog, version: string, command: TransitionDecisionCommand) {
  return apiClient.post(`${path(catalog)}/decisions`, command, { headers: { 'If-Match': version } });
}

export function useCoreCatalogTransition(catalog: TransitionCatalog, canReadUnits: boolean) {
  return useQuery({
    queryKey: ['core-catalog-transition', catalog, canReadUnits],
    queryFn: ({ signal }) => apiClient
      .get<CatalogTransition>(path(catalog), { signal })
      .then(({ data }) => data),
    staleTime: 0,
    gcTime: 0,
    refetchOnMount: 'always',
    retry: false,
  });
}
