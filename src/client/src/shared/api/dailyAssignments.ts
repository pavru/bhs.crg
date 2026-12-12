import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import type { ReportInput, ReportShift, WorkReport } from './workReports';

const api = '/work/daily-assignments';
const key = ['work', 'daily-assignments'] as const;
const siteCollection = (extra: boolean) => `${api}/${extra ? 'extra-sites' : 'sites'}`;
const pathForSite = (id: string, extra: boolean) => `${siteCollection(extra)}/${encodeURIComponent(id)}`;
const siteKey = (id: string, extra: boolean) => [...key, 'site', id, extra] as const;
const mineKey = [...key, 'mine'] as const;

export interface AssignmentSite { id: string; name: string; today: string }
export interface Choice { id: string; name: string }
export interface WorkTypeChoice extends Choice { unitId: string; unitName?: string | null }
export type WorkState = 'assigned' | 'pending' | 'completed';
export interface AssignmentRow {
  id?: string | null;
  scheduleWorkId?: string | null;
  workTypeId: string;
  sectionId?: string | null;
  sectionName?: string | null;
  unitId: string;
  unitName?: string | null;
  name: string;
  plannedVolume?: number | null;
  excluded: boolean;
  version: string;
  state: WorkState | 'excluded';
  scheduleWorkState?: WorkState | null;
  isExtra?: boolean;
}
export interface AssignmentEmployee { employeeId: string; name: string; assigned: boolean; items: AssignmentRow[] }
export interface WorkBalance {
  scheduleWorkId: string;
  name: string;
  unitName?: string | null;
  total?: number | null;
  accepted: number;
  submitted: number;
  remaining?: number | null;
  available?: number | null;
  state: WorkState;
  needsCrewReview: boolean;
}
export interface AssignmentSource {
  state: 'ready' | 'choose' | 'empty' | 'missing' | 'hidden' | 'not-connected';
  configuredId?: string | null;
  scheduleId?: string | null;
  version: string;
  options: Choice[];
}
export interface DailyAssignment {
  constructionId: string;
  name: string;
  date: string;
  source?: AssignmentSource | null;
  employees: AssignmentEmployee[];
  workBalances?: WorkBalance[] | null;
  sections?: Choice[] | null;
}
interface WorkTypeCatalog { items: WorkTypeChoice[]; more: boolean; reason?: string | null }

export function useDailyAssignmentSites(extra = false) {
  return useQuery({
    queryKey: [...key, 'sites', extra],
    queryFn: ({ signal }) => apiClient.get<{ items: AssignmentSite[] }>(siteCollection(extra), { signal }).then(r => r.data.items),
  });
}

export function useDailyAssignment(site: string, date: string, extra = false) {
  return useQuery({
    queryKey: [...siteKey(site, extra), date || null],
    enabled: !!site,
    refetchOnMount: 'always',
    queryFn: ({ signal }) => apiClient.get<DailyAssignment>(pathForSite(site, extra),
      { params: { date: date || undefined }, signal }).then(r => r.data),
  });
}

export function useOwnDailyAssignments(date: string) {
  return useQuery({
    queryKey: [...mineKey, date || null],
    refetchOnMount: 'always',
    queryFn: ({ signal }) => apiClient.get<{ items: DailyAssignment[]; reason?: string | null }>(`${api}/mine`,
      { params: { date: date || undefined }, signal }).then(r => r.data),
  });
}

export function useDailyAssignmentWorkTypes(site: string, q: string, enabled: boolean, extra = false) {
  return useQuery({
    queryKey: [...key, 'work-types', site, q, extra], enabled,
    queryFn: ({ signal }) => apiClient.get<WorkTypeCatalog>(`${pathForSite(site, extra)}/catalog/work-types`,
      { params: { q }, signal }).then(r => r.data),
  });
}

export interface AssignmentWorkKind { id: string; requiresLocation: boolean; requiresMaterials: boolean; variants: Choice[] }

export interface AssignmentReportCatalog {
  items: AssignmentRow[];
  kinds: AssignmentWorkKind[];
  savedMaterialLineIds?: string[];
}

export const assignmentReportContextKey = (site: string, date: string, shift: ReportShift) =>
  [...mineKey, 'report-context', site, date, shift] as const;

export function useAssignmentReportContext(site: string, date: string, shift: ReportShift, enabled = true) {
  return useQuery({
    queryKey: assignmentReportContextKey(site, date, shift), enabled,
    queryFn: ({ signal }) => apiClient.get<AssignmentReportCatalog & { restricted: boolean; periodClosed: boolean; report: WorkReport | null }>(
      `${api}/mine/site-report-context`, { params: { site, date, shift }, signal }).then(r => r.data),
  });
}

export type AssignmentMaterialSource = { site: string; date: string; assignment: string } | { reportId: string; lineId: string };

export function useAssignmentMaterials(source: AssignmentMaterialSource, q: string, enabled: boolean) {
  const path = 'assignment' in source ? `/site-report-materials/${source.assignment}`
    : `/site-reports/${source.reportId}/lines/${source.lineId}/materials`;
  const params = 'assignment' in source ? { site: source.site, date: source.date, q } : { q };
  return useQuery({
    queryKey: [...mineKey, 'materials', source, q], enabled,
    queryFn: ({ signal }) => apiClient.get<{ items: Choice[] | null; more: boolean }>(
      `${api}/mine${path}`, { params, signal }).then(r => r.data),
  });
}

export function saveAssignmentReport(id: string, version: string, input: ReportInput, changeId: string) {
  return apiClient.put<WorkReport>(`${api}/mine/site-reports/${id}`, { ...input, changeId },
    { headers: { 'If-Match': version } }).then(r => r.data);
}

export function useExtraAssignmentCandidates(site: string, date: string, q: string, enabled: boolean) {
  return useQuery({
    queryKey: [...key, 'extra-candidates', site, date, q], enabled,
    queryFn: ({ signal }) => apiClient.get<{ items: Omit<AssignmentEmployee, 'items'>[]; more: boolean }>(
      `${pathForSite(site, true)}/candidates`, { params: { date, q }, signal }).then(r => r.data),
  });
}

export function useDailyAssignmentWrites(site: string, extra = false) {
  const qc = useQueryClient();
  const base = pathForSite(site, extra);
  const refresh = () => Promise.all([
    qc.invalidateQueries({ queryKey: siteKey(site, extra) }),
    qc.invalidateQueries({ queryKey: mineKey }),
  ]);
  const source = useMutation({
    mutationFn: ({ id, version }: { id: string; version: string }) =>
      apiClient.put(`${base}/source/${id}`, {}, { headers: { 'If-Match': version } }),
    onSuccess: refresh,
  });
  const create = useMutation({
    mutationFn: ({ employee, date, id, ...body }: {
      employee: string; date: string; id: string; workTypeId: string; sectionId: string | null; plannedVolume: number | null;
    }) => apiClient.put(`${base}/employees/${employee}/dates/${date}/manual/${id}`, body, { headers: { 'If-Match': '0' } }),
    onSuccess: refresh,
  });
  const change = useMutation({
    mutationFn: ({ row, employee, date, ...body }: {
      row: AssignmentRow; employee: string; date: string; plannedVolume: number | null; excluded: boolean;
    }) => apiClient.put(row.scheduleWorkId
      ? `${base}/employees/${employee}/dates/${date}/schedule-works/${row.scheduleWorkId}`
      : `${base}/manual/${row.id}`, body, { headers: { 'If-Match': row.version } }),
    onSuccess: refresh,
  });
  return { source, create, change, refresh };
}
