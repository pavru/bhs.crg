import { keepPreviousData, queryOptions, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import { invalidateConstructionProgress } from './progress';
import { invalidateQualityMaterials } from './qualityDocs';
import type { NomenclatureCandidates } from './nomenclatureCandidates';
import type { NomenclatureSearchResult } from './invoices';
import type { EstimateMaterial, EstimateRow, HiddenPart, PlanMark } from './planningEstimates';
import type { CommonDataEntry } from './types';
import { useListDocumentTypes } from './documentTypes';
import { ownDoorRoot, WORK_TYPE_CODE } from './commonData';
import { directoryMissingOf, type DirectoryMissingRefusal } from './directoryMissing';
import { branchParams, WORK_TYPE_CHOICES } from './workTypeGroups';

/**
 * Сопоставление строк смет с видами работ и материалов с номенклатурой (change `plan-09-estimate-ui`, ТЗ PLAN-6.1,
 * PLAN-9.1) и списки запомненного.
 *
 * ⚠️ Версию называет РЕДАКЦИЯ заголовком `If-Match`, и каждое сопоставление её сдвигает. Окно, которое сопоставляет
 * раздел за разделом, держит версию из ответа, а не из кэша сметы: перечитанная смета догнала бы её позже
 * следующего нажатия, и своя же правка вернулась бы отказом «редакцию тем временем изменили».
 */

/** Чем сопоставили: обе единицы и коэффициент между ними — ошибка «в сто раз» видна сразу. */
export interface MatchUnits {
  sourceUnit: string | null;
  unit: string | null;
  factor: number | null;
}

/** Что запомнилось. `failed` — запомнить НЕ удалось, а сопоставление записано. */
export interface MatchMemory {
  remembered: number;
  replaced: number;
  failed: boolean;
}

/** Строка, которую массовое сопоставление не тронуло: `alreadyMatched`, `differentUnit`, `material`. */
export interface SkippedRow {
  rowId: string;
  order: number;
  reason: string;
  text: string;
}

export interface RowMatchResult {
  row: EstimateRow;
  version: string;
  units: MatchUnits;
  memory: MatchMemory;
  hidden?: HiddenPart[];
}

export interface LinesMatchResult {
  matched: number;
  skipped: SkippedRow[];
  version: string;
  units: MatchUnits;
  memory: MatchMemory;
}

/** Выбор сметчика: вид работы, единица (не названа — единица вида работы) и коэффициент (не назван — предложенный). */
export interface RateChoice {
  workTypeId: string;
  unitId?: string | null;
  factor?: number | null;
}

export interface WorkAssignmentChoice extends RateChoice {
  isPrimary: boolean;
  mode: 'factor' | 'explicit';
  volume?: number | null;
}

export type WorkMatchChoice = RateChoice | { assignments: WorkAssignmentChoice[] };

type ExactRateChoice = Omit<RateChoice, 'factor'> & { factor?: string };
type ExactWorkAssignment = Omit<WorkAssignmentChoice, 'factor' | 'volume'> & { factor?: string; volume?: string };
export type ExactWorkMatchChoice = ExactRateChoice | { assignments: ExactWorkAssignment[] };
export type PointRateChoice = ExactRateChoice | { workTypeId: string; unitId: string; suggestedForUnit: string };

export interface RowAssignmentPreview {
  workTypeId: string;
  workTypeName: string;
  unitId: string;
  unit: string;
  isPrimary: boolean;
  mode: WorkAssignmentChoice['mode'];
  factor: string | null;
  volume: string | null;
  reason: string | null;
}

export interface RowMatchPreview {
  version: string;
  previewFingerprint: string;
  assignments: RowAssignmentPreview[];
}

/** Вид работы на выбор: код, наименование и единица классификатора — из данных записи. */
export interface WorkTypeChoice {
  id: string;
  name: string;
  code: string | null;
  unitId: string | null;
  unitName: string | null;
}

/** Ссылка на запись в данных записи — как её кладёт форма. */
interface RecordRef { entryId?: string; displayName?: string }

export function workTypeChoice(entry: CommonDataEntry): WorkTypeChoice {
  const keys = entry.workTypeFields ?? { code: 'Код', unit: 'ЕдиницаИзмерения' };
  const unit = keys.unit ? entry.data[keys.unit] as RecordRef | undefined : undefined;
  const code = entry.workTypeFields?.codeText ?? (keys.code ? entry.data[keys.code] : undefined);
  return {
    id: entry.id,
    name: entry.displayName,
    code: typeof code === 'string' && code.trim() ? code.trim() : null,
    unitId: unit?.entryId ?? null,
    unitName: unit?.displayName ?? null,
  };
}


/** Запасные слова отказа «классификатор не заведён» — если сервер их не прислал. */
export const WORK_TYPES_MISSING = 'Классификатор видов работ ещё не заведён.';

/** Виды работ на выбор; `missing` — классификатор не заведён, и `items` тогда пуст. */
export interface WorkTypeChoices {
  items: WorkTypeChoice[];
  missing: DirectoryMissingRefusal | null;
}

/**
 * Виды работ НА ВЫБОР (архивных нет) — классификатор целиком: видов десятки, не тысячи.
 *
 * Незаведённый классификатор (`directory-missing`, [WORK-59] [CORE-20.4]) — значение `missing`, а не
 * исключение: это состояние экземпляра, а не поломка чтения. Исключением отказ повторялся бы по `retry`
 * и рисовался бы веткой ошибки, а пустым списком — сливался бы с «классификатор пуст».
 */
export function useWorkTypeChoices(enabled = true, branch = '') {
  return useQuery({
    queryKey: branch ? [...WORK_TYPE_CHOICES, branch] : WORK_TYPE_CHOICES,
    queryFn: async (): Promise<WorkTypeChoices> => {
      try {
        const r = await apiClient.get<CommonDataEntry[]>('/work-types', { params: { purpose: 'choice', ...branchParams(branch) } });
        return { items: r.data.map(workTypeChoice), missing: null };
      } catch (e) {
        const missing = directoryMissingOf(e, WORK_TYPES_MISSING);
        if (missing) return { items: [], missing };
        throw e;
      }
    },
    enabled,
    staleTime: 60_000,
  });
}

export interface UnitFactor {
  factor: number | null;
  factorExact?: string | null;
  sourceUnit: string | null;
  unitId: string;
  unit: string;
  /** Почему коэффициента нет; `null` — он есть. */
  reason: string | null;
}

/** Коэффициент из единицы расценки в единицу классификатора — тем же правилом, что у сопоставления, без записи. */
export function unitFactorQuery(sourceUnit: string | null, unitId: string | null) {
  return {
    queryKey: ['planning', 'unit-factor', sourceUnit, unitId],
    queryFn: () => apiClient.get<UnitFactor>('/plan/unit-factor', { params: { sourceUnit: sourceUnit ?? undefined, unitId } })
      .then(r => r.data),
    enabled: unitId !== null,
    staleTime: 5 * 60_000,
  };
}

export function useUnitFactor(sourceUnit: string | null, unitId: string | null) {
  return useQuery(unitFactorQuery(sourceUnit, unitId));
}

const UNIT_CHOICES = ['planning', 'unit-choices'] as const;

function unitChoiceQuery(unitTypeId: string | null | undefined, choiceTypeIds: readonly string[]) {
  return queryOptions({
    queryKey: [...UNIT_CHOICES, unitTypeId, choiceTypeIds],
    queryFn: async ({ signal }) => {
      const results = await Promise.all(choiceTypeIds.map(typeId => apiClient.get<CommonDataEntry[]>('/common-data', {
        params: { purpose: 'choice', scope: 'System', typeId },
        signal,
      })));
      return results.flatMap(r => r.data.filter(e => e.scopeId == null).map(e => ({ id: e.id, name: e.displayName })))
        .sort((a, b) => a.name.localeCompare(b.name, 'ru'));
    },
    staleTime: 60_000,
  });
}

/**
 * Единицы для короткой формы — из эффективной цели поля нового вида работы.
 * Состав семейства цели передаёт сервер вместе с типом.
 */
export function useUnitChoices(enabled: boolean) {
  const qc = useQueryClient();
  const types = useListDocumentTypes();
  const workType = types.data && ownDoorRoot(types.data, WORK_TYPE_CODE);
  const unitTypeId = workType?.workTypeUnitTypeId;
  const choiceTypeIds = workType?.workTypeUnitChoiceTypeIds ?? [];
  const entries = useQuery({
    ...unitChoiceQuery(unitTypeId, choiceTypeIds),
    enabled: enabled && !!unitTypeId && choiceTypeIds.length > 0,
  });
  return {
    data: types.data && !choiceTypeIds.length ? [] : entries.data,
    isError: types.isError || entries.isError,
    error: types.error ?? entries.error,
    target: workType && unitTypeId ? { workTypeId: workType.id, unitTypeId } : null,
    reload: async () => {
      await qc.cancelQueries({ queryKey: UNIT_CHOICES });
      await qc.invalidateQueries({ queryKey: UNIT_CHOICES, refetchType: 'none' });
      const fresh = await types.refetch();
      if (!fresh.isSuccess) return;
      const current = ownDoorRoot(fresh.data, WORK_TYPE_CODE);
      const choices = current?.workTypeUnitChoiceTypeIds;
      if (current?.workTypeUnitTypeId && choices?.length) {
        // useQuery показывает ошибку перечитывания в форме, включая отказ при старом кэше.
        await qc.prefetchQuery(unitChoiceQuery(current.workTypeUnitTypeId, choices));
      }
    },
  };
}

/** Новый вид работы из окна сопоставления (CORE-8, WORK-59): своя дверь классификатора, право `core.worktypes.edit`. */
export interface NewWorkType {
  code: string;
  name: string;
  unit: { id: string; name: string };
  target?: { workTypeId: string; unitTypeId: string };
}

export function useCreateWorkType() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (w: NewWorkType) => apiClient.post<CommonDataEntry>('/work-types', {
      displayName: `${w.code} ${w.name}`.trim(),
      workType: { code: w.code, name: w.name, unitId: w.unit.id, unitName: w.unit.name, ...w.target },
    }).then(r => workTypeChoice(r.data)),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: WORK_TYPE_CHOICES });
      void qc.invalidateQueries({ queryKey: ['planning', 'work-type-names'] });
      void invalidateQualityMaterials(qc);
    },
  });
}

/**
 * После сопоставления перечитываются строки и разделы редакции и сметы (счётчики «не сопоставлено» у редакции).
 * Версию для следующей правки окно берёт из ответа — см. описание файла.
 */
function useRevisionChanged(throwOnError = false) {
  const qc = useQueryClient();
  return () => Promise.all([
    qc.invalidateQueries({ queryKey: ['planning', 'revisions'] }, { throwOnError }),
    qc.invalidateQueries({ queryKey: ['planning', 'estimates'] }, { throwOnError }),
    invalidateConstructionProgress(qc),
  ]);
}

const ifMatch = (version: string) => ({ headers: { 'If-Match': version } });

const rowMatchUrl = (revision: string, line: string) => `/plan/revisions/${revision}/lines/${line}`;

export function useMatchRowPreview(revision: string, line: string, version: string, body: string | null, cycle: number) {
  return useQuery({
    queryKey: ['planning', 'row-match-preview', revision, line, version, body, cycle],
    enabled: body !== null,
    staleTime: 0,
    gcTime: 0,
    refetchOnWindowFocus: false,
    retry: false,
    queryFn: ({ signal }) => apiClient.post<RowMatchPreview>(`${rowMatchUrl(revision, line)}/match-preview`, body, {
      ...ifMatch(version), signal, headers: { ...ifMatch(version).headers, 'Content-Type': 'application/json' },
    }).then(r => r.data),
  });
}

export function useRefreshMatchRow() {
  const qc = useQueryClient();
  const changed = useRevisionChanged(true);
  return () => Promise.all([
    changed(),
    qc.invalidateQueries({ queryKey: WORK_TYPE_CHOICES }, { throwOnError: true }),
    qc.invalidateQueries({ queryKey: ['planning', 'unit-factor'] }, { throwOnError: true }),
    qc.invalidateQueries({ queryKey: ['planning', 'work-type-names'] }, { throwOnError: true }),
    qc.invalidateQueries({ queryKey: ['planning', 'unit-name'] }, { throwOnError: true }),
  ]);
}

/** Строка одна: выбор вида работы либо `clear` — снять сопоставление (так отменяют и подстановку запомненного). */
export function useMatchRow(revisionId: string) {
  const changed = useRevisionChanged();
  return useMutation({
    mutationFn: ({ lineId, version, choice, remember, previewFingerprint }: {
      lineId: string; version: string; choice: ExactWorkMatchChoice | null; remember: boolean; previewFingerprint?: string;
    }) => apiClient.put<RowMatchResult>(`${rowMatchUrl(revisionId, lineId)}/match`,
      choice ? { ...choice, remember, previewFingerprint } : { clear: true }, ifMatch(version)).then(r => r.data),
    onSettled: changed,
  });
}

/** Выбранные строки одним видом работы (D9 `plan-31`): одна фиксация, пропущенные — с причиной. */
export function useMatchLines(revisionId: string) {
  const changed = useRevisionChanged();
  return useMutation({
    mutationFn: ({ lineIds, version, choice, sourceUnit, remember }: {
      lineIds: string[]; version: string; choice: WorkMatchChoice; sourceUnit: string | null; remember: boolean;
    }) => apiClient.post<LinesMatchResult>(`/plan/revisions/${revisionId}/lines/match`,
      { lineIds, ...choice, sourceUnit, remember }, ifMatch(version)).then(r => r.data),
    onSettled: changed,
  });
}

/** Материал файла во всех строках редакции (D10 `plan-31`): одно решение на все его ресурсы. */
export interface MaterialGroup {
  key: string;
  sourceName: string;
  sourceCode: string | null;
  sourceUnit: string | null;
  sourceCodes: string[];
  justifications: string[];
  resourceId: string;
  canRemember: boolean;
  rows: number;
  unmatchedRows: number;
  standaloneOccurrences: number;
  embeddedOccurrences: number;
  unmatchedOccurrences: number;
  quantity: number;
  nomenclatureId: string | null;
  /** `unmatched` — есть ресурсы без позиции; `mixed` — позиции у ресурсов разные. */
  marks: PlanMark[];
}

export function useRevisionMaterials(revisionId: string) {
  return useQuery({
    queryKey: ['planning', 'revisions', revisionId, 'materials'],
    queryFn: () => apiClient.get<{ items: MaterialGroup[] }>(`/plan/revisions/${revisionId}/materials`).then(r => r.data.items),
  });
}

export type MaterialSource = 'standalone' | 'embedded';

export interface MaterialTarget {
  id: string;
  name: string | null;
  archived: boolean;
  missing: boolean;
}

export interface MaterialOccurrence {
  id: string;
  rowId: string;
  rowOrder: number;
  rowName: string;
  rowNumber: string | null;
  section: EstimateRow['lsrSection'];
  source: MaterialSource;
  name: string;
  code: string | null;
  justification: string | null;
  unit: string | null;
  quantity: number;
  target: MaterialTarget | null;
  cost?: EstimateMaterial['cost'];
}

export interface MaterialOccurrences {
  items: MaterialOccurrence[];
  total: number;
  groupTotal: number;
  nextOffset: number | null;
  targets: { target: MaterialTarget | null; count: number }[];
  version: string;
  frozen: boolean;
  hidden?: HiddenPart[];
}

export const MATERIAL_OCCURRENCES_PAGE = 25;

export function useMaterialOccurrences(revisionId: string, key: string, offset: number, source?: MaterialSource, enabled = true) {
  return useQuery({
    queryKey: ['planning', 'revisions', revisionId, 'material-occurrences', key, source, offset],
    queryFn: ({ signal }) => apiClient.get<MaterialOccurrences>(`/plan/revisions/${revisionId}/materials/occurrences`, {
      params: { key, source, offset, limit: MATERIAL_OCCURRENCES_PAGE }, signal,
    }).then(r => r.data),
    enabled,
  });
}

export interface MaterialGroupMatchResult {
  resources: number;
  matched: number;
  version: string;
  memory: MatchMemory;
}

export function useMatchMaterialGroup(revisionId: string) {
  const changed = useRevisionChanged();
  return useMutation({
    mutationFn: ({ key, nomenclatureId, version, remember, onlyUnmatched }: {
      key: string; nomenclatureId: string; version: string; remember: boolean; onlyUnmatched: boolean;
    }) => apiClient.put<MaterialGroupMatchResult>(`/plan/revisions/${revisionId}/materials/match`,
      { key, nomenclatureId, remember, onlyUnmatched }, ifMatch(version)).then(r => r.data),
    onSettled: changed,
  });
}

export function useMatchMaterialOccurrence(revisionId: string) {
  const changed = useRevisionChanged();
  return useMutation({
    mutationFn: ({ id, nomenclatureId, version, remember }: {
      id: string; nomenclatureId: string; version: string; remember: boolean;
    }) => apiClient.put<{ row: EstimateRow; version: string; memory: MatchMemory }>(
      `/plan/revisions/${revisionId}/resources/${id}/match`, { nomenclatureId, remember }, ifMatch(version)).then(r => r.data),
    onSettled: changed,
  });
}

/**
 * Похожие позиции для ресурса — того же вида ответ, что у строки счёта: окно выбора позиции общее. Спрашивается
 * при открытии материала, а не на каждую букву поиска.
 */
export function useResourceCandidates(revisionId: string, resourceId: string | null) {
  return useQuery({
    queryKey: ['planning', 'resource-candidates', revisionId, resourceId],
    queryFn: ({ signal }) => apiClient
      .get<NomenclatureCandidates>(`/plan/revisions/${revisionId}/resources/${resourceId}/candidates`, { signal })
      .then(r => r.data),
    enabled: resourceId !== null,
    staleTime: 5 * 60_000,
    retry: false,
  });
}

/** Поиск по номенклатуре для окна материала — поиск ядра, как у счетов, своим адресом модуля смет. */
export function usePlanNomenclature(query: string) {
  return useQuery({
    queryKey: ['planning', 'nomenclature', query] as const,
    queryFn: () => apiClient.get<NomenclatureSearchResult>('/plan/nomenclature', { params: { query } })
      .then(r => r.data),
    enabled: query !== '',
    // Прошлый ответ стоит, пока едет новый: иначе список мигал бы пустотой на каждую букву.
    placeholderData: keepPreviousData,
  });
}

/** Почему запомненное НЕ подставится: `lost` — цели нет, `archived` — в архиве. */
export type MatchIssue = 'lost' | 'archived' | null;

export interface RateMatch {
  id: string;
  version: string;
  rateCode: string;
  normativeBase: string | null;
  workTypeId: string;
  workTypeName: string | null;
  unitId: string;
  unitName: string | null;
  factor: number;
  factorExact?: string | null;
  sourceUnit: string | null;
  issue: MatchIssue;
  updatedAt: string;
  updatedBy: string | null;
  assignments?: (WorkAssignmentChoice & { workTypeName: string | null; unitName: string | null })[] | null;
}

export interface ResourceMatch {
  id: string;
  version: string;
  kind: 'code' | 'name' | 'nameAndUnit';
  sourceText: string;
  sourceUnit: string | null;
  legacyStatus: 'migrated' | 'conflict' | 'unresolved' | null;
  nomenclatureId: string;
  nomenclatureName: string | null;
  issue: MatchIssue;
  updatedAt: string;
  updatedBy: string | null;
}

interface MatchPage<T> {
  items: T[];
  /** Сколько под отбором ВСЕГО: без числа порция читалась бы как весь список. */
  total: number;
}

/** Порция списка запомненного; сервер больше двухсот за раз не отдаёт. */
export const MATCH_LIST_PAGE = 50;

export type MatchListKind = 'rate' | 'resource';
const LIST_PATH: Record<MatchListKind, string> = { rate: '/plan/rate-matches', resource: '/plan/resource-matches' };
const LISTS = ['planning', 'match-lists'] as const;

/** Список запомненного порциями: «Показать ещё» дочитывает следующую, а не перечитывает всё. */
export function useMatchList<T extends RateMatch | ResourceMatch>(kind: MatchListKind, query: string) {
  return useInfiniteQuery({
    queryKey: [...LISTS, kind, query],
    initialPageParam: 0,
    placeholderData: keepPreviousData,
    queryFn: ({ pageParam }) => apiClient.get<MatchPage<T>>(LIST_PATH[kind], {
      params: { query: query.trim() || undefined, skip: pageParam, take: MATCH_LIST_PAGE },
    }).then(r => r.data),
    getNextPageParam: (last, pages) => {
      const read = pages.reduce((sum, page) => sum + page.items.length, 0);
      return last.items.length > 0 && read < last.total ? read : undefined;
    },
  });
}

/**
 * Список перечитывается ДО того, как правка объявит себя законченной: строка несёт версию записи, и следующее
 * действие над ней со старой версией получило бы отказ в ответ на собственную правку. Строки смет — тоже: их
 * пометка «запомнено» показывает состояние запомненного.
 */
function useListsChanged() {
  const qc = useQueryClient();
  return () => {
    void qc.invalidateQueries({ queryKey: ['planning', 'revisions'] });
    return qc.invalidateQueries({ queryKey: LISTS });
  };
}

/** Перенацелить запомненный шифр: другой вид работы, единица или коэффициент. */
export function usePointRateMatch() {
  const qc = useQueryClient();
  const changed = useListsChanged();
  return useMutation({
    mutationFn: ({ item, choice }: { item: RateMatch; choice: PointRateChoice | { assignments: WorkAssignmentChoice[] } }) =>
      apiClient.put<RateMatch>(`${LIST_PATH.rate}/${item.id}`, choice, ifMatch(item.version)).then(r => r.data),
    onError: (_, { item, choice }) => {
      if ('suggestedForUnit' in choice) {
        return qc.invalidateQueries({ queryKey: unitFactorQuery(item.sourceUnit, choice.unitId).queryKey });
      }
    },
    onSettled: changed,
  });
}

/** Перенацелить запомненный ресурс на другую позицию номенклатуры. */
export function usePointResourceMatch() {
  const changed = useListsChanged();
  return useMutation({
    mutationFn: ({ item, nomenclatureId }: { item: ResourceMatch; nomenclatureId: string }) =>
      apiClient.put<ResourceMatch>(`${LIST_PATH.resource}/${item.id}`, { nomenclatureId }, ifMatch(item.version))
        .then(r => r.data),
    onSettled: changed,
  });
}

/** Забыть запомненное. Строки, которые оно уже сопоставило, остаются — их пометка скажет «с тех пор забыли». */
export function useForgetMatch(kind: MatchListKind) {
  const changed = useListsChanged();
  return useMutation({
    mutationFn: (item: { id: string; version: string }) =>
      apiClient.delete(`${LIST_PATH[kind]}/${item.id}`, ifMatch(item.version)),
    onSettled: changed,
  });
}
