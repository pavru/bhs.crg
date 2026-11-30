import { useQuery } from '@tanstack/react-query';
import { apiClient } from './client';
import type { ReviewReportLine } from './workReview';

export const WORK_UNLISTED_PERMISSIONS = ['work.report.review', 'work.unlisted.read'] as const;
export const WORK_UNLISTED_KEY = ['work', 'review-unlisted'] as const;
const path = '/work/review/unlisted';

export interface UnlistedHeader {
  id: string;
  employeeId: string;
  employeeName: string | null;
  unlistedSiteName: string;
  date: string;
  shift: 'day' | 'night';
  hours: number | null;
  submittedAt: string;
  version: string;
}

type UnlistedLine = Pick<ReviewReportLine, 'id' | 'variantId' | 'volume' | 'unitId' | 'sectionId' | 'location' | 'comment'> & {
  workTypeId: string | null;
  customName?: string | null;
  materials: { nomenclatureId: string | null; note: string | null }[];
  photos: { id: string; state?: 'pending' | 'stored'; originalName?: string | null }[];
};

export interface BindingReport {
  id: string;
  version: string;
  status: 'draft' | 'submitted' | 'returned' | 'accepted';
  hours: number | null;
  note: string | null;
  lines: UnlistedLine[];
}

export interface BindingLabels {
  workTypes: Record<string, string>;
  workVariants: Record<string, string>;
  units: Record<string, string>;
  materials: Record<string, string | null>;
}

interface BindingSite {
  id: string;
  name: string;
  timeZoneId: string;
  sections: { id: string; name: string }[];
}

interface UnlistedDetail {
  header: UnlistedHeader;
  report: BindingReport;
  targets: BindingSite[];
  labels: BindingLabels;
}

interface BindingPreview {
  source: BindingReport;
  target: BindingReport | null;
  site: BindingSite;
  periodClosed: boolean;
  hiddenDraft: boolean;
  autoSubmitAt: string | null;
  needsReacceptance: boolean;
  hoursDiffer: boolean;
  labels: BindingLabels;
}

export type HoursSource = 'source' | 'target';
export interface BindingInput {
  constructionId: string;
  targetId: string | null;
  targetVersion: string | null;
  hoursFrom?: HoursSource;
  sections: { lineId: string; sectionId: string | null }[];
  workTypes: { lineId: string; workTypeId: string }[];
  materials: { lineId: string; materialIndex: number; nomenclatureId: string }[];
}

export function useUnlistedQueue(offset: number) {
  return useQuery({
    queryKey: [...WORK_UNLISTED_KEY, 'queue', offset],
    queryFn: ({ signal }) => apiClient.get<{ items: UnlistedHeader[]; offset: number; limit: number; more: boolean }>(path,
      { params: { offset }, signal }).then(({ data }) => data),
  });
}

export function useUnlistedDetail(id: string) {
  return useQuery({
    queryKey: [...WORK_UNLISTED_KEY, 'detail', id],
    queryFn: ({ signal }) => apiClient.get<UnlistedDetail>(`${path}/${encodeURIComponent(id)}`, { signal }).then(({ data }) => data),
    retry: false,
  });
}

export function useUnlistedPhoto(reportId: string, photoId: string, preview: boolean) {
  return useQuery({
    queryKey: [...WORK_UNLISTED_KEY, 'photo', reportId, photoId, preview],
    queryFn: ({ signal }) => apiClient.get<Blob>(`${path}/${encodeURIComponent(reportId)}/photos/${encodeURIComponent(photoId)}${preview ? '/preview' : ''}`,
      { signal, responseType: 'blob' }).then(({ data }) => data),
    staleTime: 60_000,
  });
}

export function useUnlistedPreview(id: string, constructionId: string) {
  return useQuery({
    queryKey: [...WORK_UNLISTED_KEY, 'preview', id, constructionId],
    queryFn: ({ signal }) => apiClient.get<BindingPreview>(`${path}/${encodeURIComponent(id)}/preview`,
      { params: { constructionId }, signal }).then(({ data }) => data),
    enabled: !!constructionId,
    retry: false,
    refetchOnWindowFocus: false,
  });
}

export async function bindUnlistedReport(id: string, version: string, input: BindingInput, changeId: string) {
  const { data } = await apiClient.post<{ id: string; version: string }>(`${path}/${encodeURIComponent(id)}/bind`,
    { ...input, changeId }, { headers: { 'If-Match': version } });
  return data;
}
