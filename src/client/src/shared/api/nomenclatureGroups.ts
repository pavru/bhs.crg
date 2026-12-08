import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import { SYSTEM_CATALOG_KEY } from './systemCatalog';
import { classificationGroupPath, matchesClassificationPath, type ClassificationGroup, type ClassificationGroupWrite } from './classificationTrees';

export const NOMENCLATURE_DIRECTORY = '__nomenclature__';
export const NO_NOMENCLATURE_GROUP = '__ungrouped__';
const base = '/nomenclature';
const key = ['nomenclature-groups'] as const;
const branchKey = [...key, 'branch'] as const;

/** У новой позиции ещё нет назначений, поэтому меняется только отбор «Без группы». */
export function invalidateUngroupedNomenclature(cache: QueryClient) {
  return cache.invalidateQueries({ queryKey: [...branchKey, NO_NOMENCLATURE_GROUP] });
}

export type NomenclatureGroup = ClassificationGroup;

interface DirectoryContext {
  status: 'ready' | 'role-unavailable';
  rootTypeId: string | null;
  types: { id: string; name: string }[];
}

export interface NomenclatureAssignments {
  positionId: string;
  groupIds: string[];
  version: string;
  ineligibility: 'archived' | 'outside-family' | 'role-unavailable' | null;
}

export const nomenclaturePath = classificationGroupPath;
export const matchesNomenclaturePath = matchesClassificationPath;

export function useNomenclatureContext(enabled: boolean) {
  return useQuery({
    queryKey: [...key, 'context'], enabled,
    queryFn: ({ signal }) => apiClient.get<DirectoryContext>(`${base}/groups/context`, { signal }).then(result => result.data),
  });
}

export function useNomenclatureGroups(enabled = true) {
  return useQuery({
    queryKey: [...key, 'tree'], enabled,
    queryFn: ({ signal }) => apiClient.get<NomenclatureGroup[]>(`${base}/groups`, { signal }).then(result => result.data),
  });
}

export function useNomenclatureBranch(branch: string) {
  return useQuery({
    queryKey: [...branchKey, branch], enabled: !!branch,
    queryFn: ({ signal }) => apiClient.get<string[]>(`${base}/groups/memberships`, {
      params: branch === NO_NOMENCLATURE_GROUP ? { ungrouped: true, purpose: 'display' } : { groupId: branch, purpose: 'display' },
      signal,
    }).then(result => new Set(result.data)),
  });
}

export function useNomenclatureAssignments(id: string) {
  return useQuery({
    queryKey: [...key, 'assignments', id],
    queryFn: ({ signal }) => apiClient.get<NomenclatureAssignments>(`${base}/${id}/groups`, { signal }).then(result => result.data),
  });
}

export function useSaveNomenclatureGroup() {
  const cache = useQueryClient();
  return useMutation({
    mutationFn: ({ id, version, ...body }: ClassificationGroupWrite) => id
      ? apiClient.put(`${base}/groups/${id}`, body, { headers: { 'If-Match': version } })
      : apiClient.post(`${base}/groups`, body),
    onSuccess: () => Promise.all([
      cache.invalidateQueries({ queryKey: key }),
      cache.invalidateQueries({ queryKey: SYSTEM_CATALOG_KEY }),
    ]),
  });
}

export function useArchiveNomenclatureGroup() {
  const cache = useQueryClient();
  return useMutation({
    mutationFn: ({ id, version }: NomenclatureGroup) =>
      apiClient.post(`${base}/groups/${id}/archive`, undefined, { headers: { 'If-Match': version } }),
    onSuccess: () => Promise.all([
      cache.invalidateQueries({ queryKey: key }),
      cache.invalidateQueries({ queryKey: SYSTEM_CATALOG_KEY }),
    ]),
  });
}

export function useSaveNomenclatureAssignments(id: string) {
  const cache = useQueryClient();
  return useMutation({
    mutationFn: ({ version, groupIds }: { version: string; groupIds: string[] }) =>
      apiClient.put<NomenclatureAssignments>(`${base}/${id}/groups`, { groupIds }, { headers: { 'If-Match': version } })
        .then(result => result.data),
    onSuccess: async result => {
      cache.setQueryData([...key, 'assignments', id], result);
      await cache.invalidateQueries({ queryKey: branchKey });
    },
  });
}
