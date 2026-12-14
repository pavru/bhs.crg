import { useQuery } from '@tanstack/react-query';
import { isConflict } from '@/shared/utils/apiError';
import { apiClient } from './client';
import type { WorkMark } from './work';
import type { ReviewReportVersion } from './workReview';
import type { ReportShift, ReportStatus } from './workReports';

const root = '/work/nonproject';
export const NON_PROJECT_KEY = ['work', 'nonproject'] as const;

export interface NonProjectAssignment {
  id: string;
  employeeId: string;
  employeeName?: string;
  date: string;
  name: string;
  workTypeId?: string | null;
  unitId?: string | null;
  unitName?: string | null;
  cancelled: boolean;
  version: string;
  acceptedFacts: number;
  acceptedVolume?: number | null;
}

export interface NonProjectLine {
  id: string;
  workTypeId?: string | null;
  unitId?: string | null;
  unitName?: string | null;
  workTypeName?: string | null;
  description?: string | null;
  volume?: number | null;
  comment?: string | null;
  dailyAssignmentId?: string | null;
  assignmentCancelled?: boolean;
}

export function sameNonProjectLine(a?: NonProjectLine, b?: NonProjectLine) {
  if (!a || !b) return a === b;
  return (a.workTypeId ?? null) === (b.workTypeId ?? null) && (a.unitId ?? null) === (b.unitId ?? null) &&
    (a.description ?? '') === (b.description ?? '') && (a.volume ?? null) === (b.volume ?? null) &&
    (a.dailyAssignmentId ?? null) === (b.dailyAssignmentId ?? null) && (a.comment ?? '') === (b.comment ?? '');
}

export interface NonProjectReport {
  id: string;
  employeeId: string;
  employeeName?: string;
  date: string;
  shift: ReportShift;
  hours?: number | null;
  note?: string | null;
  status: ReportStatus;
  periodClosed?: boolean;
  currentVersion?: number;
  returnComment?: string | null;
  marks?: WorkMark[];
  seq?: number;
  version: string;
  replayed?: boolean;
  appliedVersion?: string | null;
  lines: NonProjectLine[];
}

interface WithItems<T> { items: T[] }
interface Assignments extends WithItems<NonProjectAssignment> { date: string }
interface Feed extends WithItems<NonProjectReport> { cursor: number; more: boolean }
export interface WorkChoice { id: string; name: string; unitId: string; unitName?: string }

export function useNonProjectAssignments(own: boolean, date: string, enabled = true) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'assignments', own, date],
    enabled,
    queryFn: ({ signal }) => apiClient.get<Assignments>(root + '/assignments' + (own ? '/mine' : ''),
      { params: { date: date || undefined }, signal }).then(r => r.data),
  });
}

export function useNonProjectReports(enabled = true) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'reports'],
    enabled,
    queryFn: async ({ signal }) => {
      const reports: NonProjectReport[] = [];
      let cursor = 0;
      let more = true;
      while (more) {
        const { data } = await apiClient.get<Feed>(root + '/reports', { params: { since: cursor, limit: 500 }, signal });
        reports.push(...data.items);
        more = data.more && data.cursor > cursor;
        cursor = data.cursor;
      }
      return reports;
    },
  });
}

export type NonProjectReviewList = 'queue' | 'closed' | 'corrected';

export function useNonProjectReviewQueue(offset: number, limit: number, mode: NonProjectReviewList, enabled = true) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'queue', offset, limit, mode],
    enabled,
    queryFn: ({ signal }) => apiClient.get<WithItems<NonProjectReport> & { more: boolean }>(
      root + '/reports/queue', { params: { offset, limit, closedPeriod: mode === 'closed' || undefined,
        corrected: mode === 'corrected' || undefined }, signal },
    ).then(r => r.data),
  });
}

export function useNonProjectCandidates(date: string, q: string, enabled: boolean) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'candidates', date, q],
    enabled: enabled && !!date,
    queryFn: ({ signal }) => apiClient.get<WithItems<{ employeeId: string; name: string }> & { more: boolean }>(
      root + '/assignments/candidates', { params: { date, q }, signal },
    ).then(r => r.data),
  });
}

export function useNonProjectWorkTypes(q: string, office: boolean, enabled: boolean) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'catalog', office, q],
    enabled,
    queryFn: ({ signal }) => apiClient.get<WithItems<WorkChoice>>(root + (office ? '/assignments' : '/reports') + '/catalog/work-types',
      { params: { q }, signal }).then(r => r.data),
  });
}

async function readNonProjectItemsById<T>(path: string, key: string, ids: string[], signal: AbortSignal, version?: string) {
  const items: T[] = [];
  for (let start = 0; start < ids.length; start += 100) {
    const params = new URLSearchParams(ids.slice(start, start + 100).map(id => [key, id]));
    if (version !== undefined) params.set('version', version);
    const { data } = await apiClient.get<WithItems<T>>(root + path, { params, signal });
    items.push(...data.items);
  }
  return items;
}

export function useNonProjectWorkTypesById(ids: string[]) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'catalog-by-id', ids],
    enabled: ids.length > 0,
    staleTime: 0,
    queryFn: ({ signal }) => readNonProjectItemsById<WorkChoice>('/reports/catalog/work-types', 'id', ids, signal),
  });
}

export function useNonProjectAssignmentLinks(report: Pick<NonProjectReport, 'id' | 'version'>, ids: string[]) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'assignment-links', report.id, report.version, ids],
    enabled: ids.length > 0,
    staleTime: 0,
    retry: (count, error) => count < 1 && !isConflict(error),
    queryFn: ({ signal }) => readNonProjectItemsById<string>(
      '/reports/' + encodeURIComponent(report.id) + '/assignment-links', 'assignmentId', ids, signal, report.version),
  });
}

const version = (seen: string) => ({ headers: { 'If-Match': seen } });

export const saveNonProjectAssignment = (id: string, assignment: {
  employeeId: string; date: string; workTypeId?: string; unitId?: string; description?: string;
}, replacing?: NonProjectAssignment) => replacing
  ? apiClient.post(root + '/assignments/' + replacing.id + '/replace', { id, assignment }, version(replacing.version))
  : apiClient.put(root + '/assignments/' + id, assignment, version('0'));

export const cancelNonProjectAssignment = (row: NonProjectAssignment) =>
  apiClient.post(root + '/assignments/' + row.id + '/cancel', null, version(row.version));

export type NonProjectSave = Pick<NonProjectReport, 'date' | 'shift' | 'hours' | 'note' | 'lines'> & { changeId: string };

export const readNonProjectReport = (id: string) =>
  apiClient.get<NonProjectReport>(root + '/reports/' + id).then(r => r.data);

export function useNonProjectReviewCard(id: string) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'review-card', id],
    refetchOnMount: 'always',
    queryFn: ({ signal }) => apiClient.get<{
      report: NonProjectReport; history: WithItems<ReviewReportVersion> & { atClosingVersion: number | null };
    }>(root + '/reports/' + encodeURIComponent(id), { params: { includeVersions: true }, signal }).then(r => r.data),
  });
}

export function useNonProjectSnapshot(id: string, number?: number) {
  return useQuery({
    queryKey: [...NON_PROJECT_KEY, 'snapshot', id, number],
    enabled: number !== undefined,
    queryFn: ({ signal }) => apiClient.get<NonProjectReport>(root + '/reports/' + encodeURIComponent(id) + '/versions/' + number,
      { signal }).then(r => r.data),
  });
}

export const saveNonProjectReport = (id: string, seen: string, body: NonProjectSave) =>
  apiClient.put<NonProjectReport>(root + '/reports/' + id, body, version(seen)).then(r => r.data);

export const correctNonProjectReport = (id: string, seen: string, report: NonProjectSave, reason: string) =>
  apiClient.post<NonProjectReport>(root + '/reports/' + id + '/correction', { report, reason }, version(seen)).then(r => r.data);

export const actOnNonProjectReport = (id: string, seen: string, action: 'submit' | 'accept' | 'return', changeId: string,
  comment?: string) =>
  apiClient.post<NonProjectReport>(root + '/reports/' + id + '/' + action, { changeId, comment }, version(seen)).then(r => r.data);
