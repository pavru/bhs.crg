import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import { SYSTEM_CATALOG_KEY } from './systemCatalog';
import type { CatalogScope, CommonDataEntry } from './types';

export interface WorkTypeGroup {
  id: string;
  name: string;
  parentId: string | null;
  version: string;
  path: string[];
}

interface Assignments {
  workTypeId: string;
  version: string;
  groupIds: string[];
}

const GROUPS = ['work-type-groups'] as const;
const MEMBERSHIPS = ['common-data', 'work-type-group-memberships'] as const;
export const WORK_TYPE_CHOICES = ['planning', 'work-type-choices'] as const;
export const UNGROUPED = 'ungrouped';
export const groupPath = (group: WorkTypeGroup) => group.path.join(' / ');
export const branchParams = (branch: string) => branch === UNGROUPED ? { ungrouped: true }
  : branch ? { groupId: branch } : {};

const ifMatch = (version: string) => ({ headers: { 'If-Match': version } });
const assignmentsKey = (id: string) => [...GROUPS, 'assignments', id];
const assignmentsUrl = (id: string) => `/work-types/${id}/groups`;

export function useWorkTypeGroups(enabled = true) {
  return useQuery({
    queryKey: GROUPS,
    queryFn: () => apiClient.get<WorkTypeGroup[]>('/work-types/groups').then(r => r.data),
    enabled,
  });
}

export function useWorkTypeGroupMemberships(scope: CatalogScope, scopeId: string | null) {
  return useQuery({
    queryKey: [...MEMBERSHIPS, scope, scopeId],
    queryFn: () => apiClient.get<{ workTypeId: string; groupId: string }[]>('/work-types/groups/memberships', {
      params: { scope, scopeId },
    }).then(r => r.data),
  });
}

export function useWorkTypeBranch(branch: string, scope: CatalogScope, scopeId: string | null) {
  return useQuery({
    queryKey: ['common-data', 'work-type-branch', branch, scope, scopeId],
    queryFn: () => apiClient.get<CommonDataEntry[]>('/work-types', {
      params: { purpose: 'display', scope, scopeId, ...branchParams(branch) },
    }).then(r => new Set(r.data.map(row => row.id))),
    enabled: Boolean(branch),
  });
}

export function useWorkTypeAssignments(id: string) {
  return useQuery({
    queryKey: assignmentsKey(id),
    queryFn: ({ signal }) => apiClient.get<Assignments>(assignmentsUrl(id), { signal }).then(r => r.data),
  });
}

function useInvalidateGrouping() {
  const qc = useQueryClient();
  return () => Promise.all([
    qc.invalidateQueries({ queryKey: GROUPS, exact: true }),
    qc.invalidateQueries({ queryKey: MEMBERSHIPS }),
    qc.invalidateQueries({ queryKey: WORK_TYPE_CHOICES }),
    qc.invalidateQueries({ queryKey: SYSTEM_CATALOG_KEY }),
    qc.invalidateQueries({ queryKey: ['common-data', 'work-type-branch'] }),
  ]);
}

export function useSaveWorkTypeAssignments(id: string) {
  const qc = useQueryClient();
  const invalidate = useInvalidateGrouping();
  return useMutation({
    mutationFn: ({ version, groupIds }: { version: string; groupIds: string[] }) =>
      apiClient.put<Assignments>(assignmentsUrl(id), { groupIds }, ifMatch(version)).then(r => r.data),
    onSuccess: async saved => {
      const key = assignmentsKey(id);
      // Фоновое чтение могло взять снимок до записи.
      await qc.cancelQueries({ queryKey: key, exact: true });
      qc.setQueryData(key, saved);
      await invalidate();
    },
  });
}

type GroupWrite =
  | { kind: 'create'; name: string; parentId: string | null }
  | { kind: 'update'; group: WorkTypeGroup; name: string; parentId: string | null }
  | { kind: 'archive'; group: WorkTypeGroup };

export function useWriteWorkTypeGroup() {
  const invalidate = useInvalidateGrouping();
  return useMutation({
    mutationFn: (command: GroupWrite) => {
      const base = '/work-types/groups';
      if (command.kind === 'archive')
        return apiClient.post(`${base}/${command.group.id}/archive`, {}, ifMatch(command.group.version));
      const body = { name: command.name, parentId: command.parentId };
      return command.kind === 'create' ? apiClient.post(base, body)
        : apiClient.put(`${base}/${command.group.id}`, body, ifMatch(command.group.version));
    },
    onSuccess: invalidate,
  });
}
