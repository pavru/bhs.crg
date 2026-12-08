import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import { SYSTEM_CATALOG_KEY } from './systemCatalog';

// Канонический тип ядра доступен по ID даже пользователям без чтения схем.
export const CLASSIFICATION_GROUP_TYPE_ID = 'ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9';
export const CLASSIFICATION_TREES_PATH = '/common-data/classification-trees';
export const classificationTreesKey = ['classificationTrees'] as const;
const base = '/classification-trees';
const groupsKey = (tree: string) => [...classificationTreesKey, 'groups', tree] as const;

export interface ClassificationTree {
  code: string;
  label: string;
}

export interface ClassificationGroup {
  id: string;
  parentId: string | null;
  name: string;
  path: string[];
  version: string;
}

export type ClassificationGroupWrite = { id?: string; version?: string; name: string; parentId: string | null };

export const classificationGroupPath = (group: ClassificationGroup) => group.path.join(' / ');
export const matchesClassificationPath = (group: ClassificationGroup, query: string) =>
  classificationGroupPath(group).toLocaleLowerCase('ru').includes(query.trim().toLocaleLowerCase('ru').replace(/\s*\/\s*/g, ' / '));

export function classificationTreeUrl(tree: string, branch?: string) {
  const params = new URLSearchParams({ tree });
  if (branch) params.set('branch', branch);
  return `${CLASSIFICATION_TREES_PATH}?${params}`;
}

export function useClassificationTrees() {
  return useQuery({
    queryKey: classificationTreesKey,
    queryFn: ({ signal }) => apiClient.get<ClassificationTree[]>(base, { signal }).then(result => result.data),
  });
}

export function useClassificationGroups(tree: string, enabled = true) {
  return useQuery({
    queryKey: groupsKey(tree),
    enabled,
    queryFn: ({ signal }) => apiClient.get<ClassificationGroup[]>(`${base}/groups`, { params: { tree }, signal })
      .then(result => result.data),
  });
}

export function useSaveClassificationGroup(tree: string) {
  const cache = useQueryClient();
  return useMutation({
    mutationFn: ({ id, version, ...body }: ClassificationGroupWrite) => id
      ? apiClient.put(`${base}/groups/${id}`, body, { params: { tree }, headers: { 'If-Match': version } })
      : apiClient.post(`${base}/groups`, body, { params: { tree } }),
    onSuccess: () => Promise.all([
      cache.invalidateQueries({ queryKey: groupsKey(tree) }),
      cache.invalidateQueries({ queryKey: SYSTEM_CATALOG_KEY }),
    ]),
  });
}

export function useArchiveClassificationGroup(tree: string) {
  const cache = useQueryClient();
  return useMutation({
    mutationFn: ({ id, version }: ClassificationGroup) => apiClient.post(
      `${base}/groups/${id}/archive`, undefined, { params: { tree }, headers: { 'If-Match': version } }),
    onSuccess: () => Promise.all([
      cache.invalidateQueries({ queryKey: groupsKey(tree) }),
      cache.invalidateQueries({ queryKey: SYSTEM_CATALOG_KEY }),
    ]),
  });
}
