import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import type { FactDiagnostics } from './progress';

export type PositionProgressState = 'ok' | 'partial' | 'hidden' | 'not-connected';

export interface PositionFactSummary {
  key: string;
  date: string;
  shift: 'day' | 'night';
  sectionId: string | null;
  sectionName: string | null;
  unitId: string | null;
  accepted: number;
  remaining: number;
  state: 'distributed' | 'stale' | 'missing-source' | 'unallocated';
}

export interface PositionProgressRow {
  rowId: string;
  unitId: string;
  plan: number | null;
  actual: number | null;
  percent: number | null;
  state: PositionProgressState | 'review';
  facts: PositionFactSummary[];
}

interface PositionProgressPage {
  constructionId: string;
  state: PositionProgressState;
  permission: string | null;
  canAllocate: boolean;
  diagnostics: FactDiagnostics | null;
  items: PositionProgressRow[];
  next: string | null;
}

export interface PositionFactTarget {
  revisionId: string;
  rowId: string;
  assignmentId: string;
  estimateName: string;
  revision: number;
  rowNumber: string;
  rowName: string;
  plan: number | null;
  editable: boolean;
}

interface PositionFactPart {
  assignmentId: string;
  volume: number;
}

export interface PositionFactView {
  fact: PositionFactSummary;
  version: string;
  targets: PositionFactTarget[];
  previous: (PositionFactPart & { revisionId: string; rowId: string })[];
}

export const positionProgressKey = (revisionId: string) => ['planning', 'revisions', revisionId, 'position-progress'] as const;
const allocationKey = (site: string, key: string) => ['planning', 'position-allocation', site, key] as const;
const allocationPath = (site: string, key: string) => `/plan/constructions/${site}/position-progress/allocations/${key}`;

export function usePositionProgress(revisionId: string) {
  return useQuery({
    queryKey: positionProgressKey(revisionId),
    queryFn: async ({ signal }) => {
      const read = async (cursor?: string) => (await apiClient.get<PositionProgressPage>(
        `/plan/revisions/${revisionId}/position-progress`, { params: { cursor, limit: 1000 }, signal },
      )).data;
      const first = await read();
      const items = [...first.items];
      let next = first.next;
      while (next) {
        const page = await read(next);
        items.push(...page.items);
        next = page.next;
      }
      return { ...first, items };
    },
  });
}

export function usePositionAllocation(site: string, key: string) {
  return useQuery({
    queryKey: allocationKey(site, key),
    queryFn: ({ signal }) => apiClient.get<PositionFactView>(allocationPath(site, key), { signal }).then(r => r.data),
  });
}

export function useSavePositionAllocation(site: string, key: string) {
  const cache = useQueryClient();
  return useMutation({
    mutationFn: ({ version, unitId, parts }: { version: string; unitId: string | null; parts: PositionFactPart[] }) =>
      apiClient.put(allocationPath(site, key), { unitId, parts }, { headers: { 'If-Match': version } }),
    // После записи факт мог измениться в Work. Перечитываем область и все открытые сметные редакции.
    onSuccess: () => Promise.all([
      cache.invalidateQueries({ queryKey: allocationKey(site, key) }),
      cache.invalidateQueries({ predicate: query => query.queryKey[0] === 'planning'
        && query.queryKey[1] === 'revisions' && query.queryKey[3] === 'position-progress' }),
    ]),
  });
}
