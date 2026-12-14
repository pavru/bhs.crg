import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { apiClient } from './client';

const root = '/onec/nomenclature';
const deskKey = ['onec-nomenclature'] as const;
export const onecStatusKey = [...deskKey, 'status'] as const;
export const ONEC_NOMENCLATURE_READ = ['core.onec.read', 'core.onec-nomenclature.read'];
export const ONEC_NOMENCLATURE_REFRESH = ['core.onec.refresh', 'core.onec-nomenclature.refresh'];
export const ONEC_NOMENCLATURE_MATCH = ['core.onec.match', 'core.onec-nomenclature.match'];

export interface OnecContext {
  sourceId: string;
  generationId: string;
}
export interface OnecAttempt {
  status: 'Queued' | 'Running' | 'Succeeded' | 'Failed' | 'Interrupted' | 'Cancelled';
  createdAt: string;
  finishedAt: string | null;
  errorCode: string | null;
}
export interface OnecStatus {
  sourceId: string | null;
  profile: string | null;
  enabled: boolean;
  generationId: string | null;
  lastSucceededAt: string | null;
  lastAttempt: OnecAttempt | null;
}
export interface OnecSummary {
  localPositionId: string;
  status: 'eligible' | 'archived' | 'unavailable';
  name: string | null;
  type: string | null;
}
export interface OnecNode {
  kind: 'Nomenclature' | 'Category' | 'Unit';
  refKey: string;
  parentKey: string | null;
  unitKey: string | null;
  code: string | null;
  description: string | null;
  article: string | null;
  isFolder: boolean;
  deletionMark: boolean;
  itemType?: string | null;
  hasMatch: boolean;
  match: OnecSummary | null;
}
export type ExternalStatus = 'eligible' | 'missing' | 'folder' | 'markedForDeletion' | 'ineligibleType';
export interface OnecDetail extends OnecContext {
  refKey: string;
  externalStatus: ExternalStatus;
  hasMatch: boolean;
  target: OnecSummary | null;
  version: string;
}
export interface OnecTarget {
  id: string;
  name: string | null;
  type: string;
  article: string | null;
  unit: string | null;
}
interface Page<T> {
  items: T[];
  nextOffset: number | null;
}

export const snapshotKey = (context: OnecContext, catalog: boolean) => [...deskKey, 'snapshot', context, catalog] as const;
export const missingKey = (context: OnecContext, catalog: boolean) => [...deskKey, 'missing', context, catalog] as const;
export const detailKey = (context: OnecContext, refKey: string, catalog: boolean) =>
  [...deskKey, 'detail', context, refKey, catalog] as const;
export const targetsKey = [...deskKey, 'targets'] as const;

export const isActiveAttempt = (attempt: OnecAttempt | null | undefined) =>
  attempt?.status === 'Queued' || attempt?.status === 'Running';

export function useOnecStatus() {
  return useQuery({
    queryKey: onecStatusKey,
    queryFn: ({ signal }) => apiClient.get<OnecStatus>(root + '/status', { signal }).then(r => r.data),
    refetchInterval: query => isActiveAttempt(query.state.data?.lastAttempt) ? 1000 : 15000,
  });
}
export function useOnecAttempts(sourceId: string | null, enabled: boolean) {
  return useQuery({
    queryKey: [...deskKey, 'attempts', sourceId],
    enabled,
    staleTime: 0,
    queryFn: ({ signal }) => apiClient.get<Page<OnecAttempt> & { sourceId: string }>(root + '/attempts', {
      signal, params: { limit: 5 },
    }).then(r => r.data.sourceId === sourceId ? r.data.items : []),
  });
}

export const refreshOnec = () => apiClient.post(root + '/refresh', undefined, {
  params: { direction: 'stock' },
});

export class OnecContextChanged extends Error {}

async function readPage<T>(path: string, context: OnecContext, offset: number, signal: AbortSignal) {
  const { data } = await apiClient.get<Page<T> & OnecContext>(path, {
    signal, params: { generationId: context.generationId, offset, limit: 500 },
  });
  if (data.sourceId !== context.sourceId || data.generationId !== context.generationId) {
    throw new OnecContextChanged();
  }
  return data;
}

export function useOnecSnapshot(context: OnecContext, catalog: boolean) {
  return useInfiniteQuery({
    queryKey: snapshotKey(context, catalog),
    queryFn: ({ pageParam, signal }) => readPage<OnecNode>(root + '/snapshot', context, pageParam, signal),
    initialPageParam: 0,
    getNextPageParam: last => last.nextOffset,
    staleTime: 15000,
    refetchOnWindowFocus: false,
    retry: false,
  });
}

export function useOnecMissing(context: OnecContext, catalog: boolean, enabled: boolean) {
  return useInfiniteQuery({
    queryKey: missingKey(context, catalog), enabled,
    queryFn: ({ pageParam, signal }) => readPage<OnecDetail>(root + '/matches/' + context.sourceId + '/missing', context, pageParam, signal),
    initialPageParam: 0,
    getNextPageParam: last => last.nextOffset,
    staleTime: 15000,
    refetchOnWindowFocus: false,
    retry: false,
  });
}

const positionPath = (context: OnecContext, refKey: string) =>
  root + '/matches/' + context.sourceId + '/positions/' + refKey;

export function useOnecDetail(context: OnecContext, refKey: string, catalog: boolean) {
  return useQuery({
    queryKey: detailKey(context, refKey, catalog),
    queryFn: ({ signal }) => apiClient.get<OnecDetail>(positionPath(context, refKey), {
      signal, params: { generationId: context.generationId },
    }).then(r => r.data),
    staleTime: 0,
    retry: false,
  });
}

export function useOnecTargets(q: string) {
  return useInfiniteQuery({
    queryKey: [...targetsKey, q],
    queryFn: ({ pageParam, signal }) => apiClient.get<Page<OnecTarget>>(root + '/match-targets', {
      signal, params: { q, offset: pageParam, limit: 40 },
    }).then(r => r.data),
    initialPageParam: 0,
    getNextPageParam: last => last.nextOffset,
    staleTime: 0,
    retry: false,
  });
}

export async function writeOnecMatch(detail: OnecDetail, targetId: string | null) {
  const path = positionPath(detail, detail.refKey);
  const config = { params: { generationId: detail.generationId }, headers: { 'If-Match': detail.version } };
  const response = targetId === null
    ? await apiClient.delete<OnecDetail>(path, config)
    : await apiClient.put<OnecDetail>(path, { localPositionId: targetId }, config);
  return response.data;
}
