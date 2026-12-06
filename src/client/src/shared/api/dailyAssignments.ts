import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';

const api = '/work/daily-assignments';
const key = ['work', 'daily-assignments'] as const;
const pathForSite = (id: string) => `${api}/sites/${encodeURIComponent(id)}`;
const siteKey = (id: string) => [...key, 'site', id] as const;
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

export function useDailyAssignmentSites() {
  return useQuery({
    queryKey: [...key, 'sites'],
    queryFn: ({ signal }) => apiClient.get<{ items: AssignmentSite[] }>(`${api}/sites`, { signal }).then(r => r.data.items),
  });
}

export function useDailyAssignment(site: string, date: string) {
  return useQuery({
    queryKey: [...siteKey(site), date || null],
    enabled: !!site,
    refetchOnMount: 'always',
    queryFn: ({ signal }) => apiClient.get<DailyAssignment>(pathForSite(site),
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

export function useDailyAssignmentWorkTypes(site: string, q: string, enabled: boolean) {
  return useQuery({
    queryKey: [...key, 'work-types', site, q], enabled,
    queryFn: ({ signal }) => apiClient.get<WorkTypeCatalog>(`${pathForSite(site)}/catalog/work-types`,
      { params: { q }, signal }).then(r => r.data),
  });
}

export function useDailyAssignmentWrites(site: string) {
  const qc = useQueryClient();
  const base = pathForSite(site);
  const refresh = () => Promise.all([
    qc.invalidateQueries({ queryKey: siteKey(site) }),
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
