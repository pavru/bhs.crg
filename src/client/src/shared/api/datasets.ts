import { useMutation, useQuery, useQueryClient, keepPreviousData } from '@tanstack/react-query';
import { apiClient } from './client';
import { filenameFromContentDisposition, saveBlob } from './attachments';
import { resolutionDiagnosticsPrefix } from './documentSets';
import { invalidateQualityMaterials } from './qualityDocs';
import type {
  CatalogScope, ColumnExprDef, DataSetBinding, DataSetBindingOwner, DataSetBindingPreviewResult, DataSetFile,
  DataSetPreview, DataSetSource, GostGrouping, GostGroupingGroup, MaterializeDiscriminator,
} from './types';
import { isConflict, withBlobErrorBody } from '@/shared/utils/apiError';
import {
  EXTRACTION_FIELDS, MATERIALIZATION_FIELDS, invalidateSources, refreshIfSourceMoved, sourceSaved,
} from './sourceCache';

// ── Файлы ─────────────────────────────────────────────────────────────────────

/**
 * Набор появился, заменён или удалён: сбрасываем ВЕСЬ префикс наборов, а не ключ одного уровня
 * (issue #721). С тех пор как наборы верхних уровней видны на нижних, один и тот же файл живёт
 * сразу в нескольких списках: удалив набор раздела с экрана комплекта, точечный сброс
 * ['datasets','files','Section',id] оставил бы экран комплекта показывать удалённое.
 */
function invalidateFiles(qc: ReturnType<typeof useQueryClient>) {
  qc.invalidateQueries({ queryKey: ['datasets', 'files'] });
  qc.invalidateQueries({ queryKey: ['datasets', 'available'] });
  void invalidateQualityMaterials(qc);
}

function refreshChangedDataSetFile(qc: ReturnType<typeof useQueryClient>) {
  // Ни замена содержимого, ни каскадное удаление привязок не возвращают затронутых владельцев.
  refreshDataSetBindings(qc);
  invalidateFiles(qc);
}

/**
 * Наборы уровня. `includeInherited` — вместе с наборами родительских уровней (issue #721):
 * комплект пользуется наборами своего раздела, стройки и системы, и экран уровня обязан говорить
 * то же, что селектор источника у привязки. Уровень-владелец каждого файла — в его `scope`/`scopeId`.
 */
export function useListDataSetFiles(scope: CatalogScope, scopeId?: string, includeInherited = false) {
  return useQuery<DataSetFile[]>({
    queryKey: ['datasets', 'files', scope, scopeId, includeInherited],
    queryFn: () =>
      apiClient.get('/datasets/files', { params: { scope, scopeId, includeInherited } }).then(r => r.data),
  });
}

export function useUploadDataSetFile() {
  const qc = useQueryClient();
  return useMutation<DataSetFile, Error, {
    file: File;
    name: string;
    scope: CatalogScope;
    scopeId?: string;
  }>({
    mutationFn: ({ file, name, scope, scopeId }) => {
      const form = new FormData();
      form.append('file', file);
      form.append('name', name);
      form.append('scope', scope);
      if (scopeId) form.append('scopeId', scopeId);
      return apiClient.post('/datasets/files', form).then(r => r.data);
    },
    onSuccess: () => invalidateFiles(qc),
  });
}

/**
 * Что система готова консолидировать на этом уровне — ДО создания набора (issue #606).
 * Пусто ⇒ предлагать системный набор здесь незачем: «Документы комплекта» осмысленны только
 * внутри комплекта, и на разделе пользователь упирался бы в пустой список источников.
 */
export function useSystemDataCandidates(scope: CatalogScope, scopeId?: string) {
  return useQuery<SourceCandidate[]>({
    queryKey: ['datasets', 'system-candidates', scope, scopeId],
    queryFn: () =>
      apiClient.get('/datasets/system-candidates', { params: { scope, scopeId } }).then(r => r.data),
  });
}

/** Набор без файла: сырьё — данные самой системы в границах уровня (issue #580). Идемпотентно. */
export function useCreateSystemDataSetFile() {
  const qc = useQueryClient();
  return useMutation<DataSetFile, Error, { scope: CatalogScope; scopeId?: string; name?: string }>({
    mutationFn: ({ scope, scopeId, name }) =>
      apiClient.post('/datasets/files/system', { scope, scopeId, name }).then(r => r.data),
    onSuccess: () => invalidateFiles(qc),
  });
}

export function useUpdateDataSetFile() {
  const qc = useQueryClient();
  return useMutation<DataSetFile, Error, {
    id: string;
    file: File;
    name?: string;
    scope: CatalogScope;
    scopeId?: string;
  }>({
    mutationFn: ({ id, file, name }) => {
      const form = new FormData();
      form.append('file', file);
      if (name) form.append('name', name);
      return apiClient.put(`/datasets/files/${id}`, form).then(r => r.data);
    },
    onSuccess: () => refreshChangedDataSetFile(qc),
  });
}

export function useDeleteDataSetFile() {
  const qc = useQueryClient();
  return useMutation<void, Error, { id: string; scope: CatalogScope; scopeId?: string }>({
    mutationFn: ({ id }) => apiClient.delete(`/datasets/files/${id}`).then(() => undefined),
    onSuccess: () => refreshChangedDataSetFile(qc),
  });
}

// ── Источники (ручное управление — для XML) ────────────────────────────────────

export function useCreateDataSetSource() {
  const qc = useQueryClient();
  return useMutation<DataSetSource, Error, {
    fileId: string;
    name: string;
    sheetOrPath: string;
    columnExpressions?: ColumnExprDef[] | null;
  }>({
    mutationFn: ({ fileId, ...data }) =>
      apiClient.post(`/datasets/files/${fileId}/sources`, data).then(r => r.data),
    onSuccess: () => invalidateSources(qc),
  });
}

/**
 * Правка извлечения. `ifMatch` — версия обработки (`processingVersion`, она включает извлечение) той
 * копии источника, с которой открыт редактор (issue #1141): источник изменили — 409, а не прежнее
 * извлечение поверх чужого.
 */
export function useUpdateDataSetSource() {
  const qc = useQueryClient();
  return useMutation<DataSetSource, Error, {
    id: string;
    ifMatch: string;
    name: string;
    sheetOrPath: string;
    columnExpressions?: ColumnExprDef[] | null;
  }>({
    mutationFn: ({ id, ...data }) =>
      apiClient.put(`/datasets/sources/${id}`, data).then(r => r.data),
    onSuccess: saved => sourceSaved(qc, saved, EXTRACTION_FIELDS),
    onError: e => refreshIfSourceMoved(qc, e),
  });
}

/** Лёгкое переименование источника (issue #43) — только имя, для любого источника (в т.ч. PDF-проекций). */
export function useRenameSource() {
  const qc = useQueryClient();
  return useMutation<DataSetSource, Error, { id: string; name: string }>({
    mutationFn: ({ id, name }) =>
      apiClient.put(`/datasets/sources/${id}/name`, { name }).then(r => r.data),
    onSuccess: () => invalidateSources(qc),
  });
}

/**
 * Настроить/снять материализацию источника в тип (issue #19). typeId=null снимает. `ifMatch` — версия
 * материализации (`materializationVersion`) той копии источника, с которой открыт диалог (issue #1141):
 * настройка замещается целиком, и с устаревшей копии затёрла бы чужую.
 */
export function useSetMaterialization() {
  const qc = useQueryClient();
  return useMutation<DataSetSource, Error, {
    sourceId: string;
    ifMatch: string;
    typeId: string | null;
    mapping: Record<string, string> | null;
    /** Правило выбора варианта union'а (issue #716); null — один вариант на все строки. */
    discriminator?: MaterializeDiscriminator | null;
    /** Колонка с Ид существующего документа (issue #725); null — сборка объекта из колонок. */
    byIdColumn?: string | null;
  }>({
    // Настройка сохраняется ЦЕЛИКОМ: маппинг и правило связаны, и отправить одно без другого
    // значит оставить источник в состоянии, которого сервер не пропустит.
    mutationFn: ({ sourceId, ifMatch, typeId, mapping, discriminator, byIdColumn }) =>
      apiClient.put(`/datasets/sources/${sourceId}/materialization`,
        { ifMatch, typeId, mapping, discriminator: discriminator ?? null, byIdColumn: byIdColumn ?? null })
        .then(r => r.data),
    onSuccess: saved => sourceSaved(qc, saved, MATERIALIZATION_FIELDS),
    onError: e => refreshIfSourceMoved(qc, e),
  });
}

export interface MaterializePreview {
  typeId: string | null;
  totalRows: number;
  rows: Record<string, unknown>[];
  error: string | null;
  /** Ключ варианта union'а для каждой показанной строки (issue #716); null — правила нет. */
  variants?: (string | null)[] | null;
  /** Строки, которым варианта не досталось, — поимённо: предпросмотр открывают именно ради этого. */
  skipped?: MaterializeSkippedRow[] | null;
}

export interface MaterializeSkippedRow {
  rowNumber: number;
  value: string | null;
  reasonCode: string;
  reason: string;
}

/** Предпросмотр материализации. `mapping: null` без typeId использует настройки, сохранённые на источнике.
 *  Для несохранённых настроек ключ включает тип и маппинг, чтобы перезапрашивать данные при правках. */
export function useMaterializePreview(
  sourceId: string | undefined, typeId: string | undefined,
  mapping: Record<string, string> | null, enabled: boolean,
  discriminator?: MaterializeDiscriminator | null,
  byIdColumn?: string | null,
) {
  return useQuery<MaterializePreview>({
    queryKey: ['datasets', 'materialize-preview', sourceId, typeId ?? '',
      JSON.stringify(mapping), JSON.stringify(discriminator ?? null), byIdColumn ?? ''],
    queryFn: () =>
      apiClient
        .post(`/datasets/sources/${sourceId}/materialization/preview`,
          { typeId: typeId || null, mapping, discriminator: discriminator ?? null,
            byIdColumn: byIdColumn ?? null })
        .then(r => r.data),
    enabled: !!sourceId && enabled,
    placeholderData: keepPreviousData,
  });
}

/** Пути XML-записей внутри ZIP-файла — для выбора при ручном создании источника. */
export function useListZipXmlEntries(fileId: string | undefined) {
  return useQuery<string[]>({
    queryKey: ['datasets', 'zip-xml-entries', fileId],
    queryFn: () => apiClient.get(`/datasets/files/${fileId}/zip-xml-entries`).then(r => r.data),
    enabled: !!fileId,
  });
}

/** Кандидат на источник в сыром файле (лист XLSX, top-level массив JSON, «весь файл» CSV) — подсказка. */
export interface SourceCandidate {
  name: string;
  sheetOrPath: string;
  columns: string[];
  rowCount: number;
  /** Задан → таблица документа ещё НЕ распознана (issue #385): сначала «Распознать таблицу»
   *  (страница документа), после чего кандидат становится готовым. null/undefined — готов сразу. */
  firstPageIndex?: number | null;
  /** Оговорка к данным консолидации (issue #626): показываем ДО создания источника, иначе о ней
   *  узнают только постфактум, в списке источников. */
  warning?: string | null;
  /** Сколько источников на эту консолидацию уже есть (issue #717). >0 — кандидат остаётся видимым
   *  («уже добавлен · Добавить ещё»), а не исчезает: второй список с другим фильтром законен. */
  existingCount?: number;
}

/** Детект кандидатов на источник (без персиста) — подсказки в один клик в диалоге создания. */
export function useSourceCandidates(fileId: string | undefined) {
  return useQuery<SourceCandidate[]>({
    queryKey: ['datasets', 'source-candidates', fileId],
    queryFn: () => apiClient.get(`/datasets/files/${fileId}/source-candidates`).then(r => r.data),
    enabled: !!fileId,
  });
}

export interface ExpressionPreviewSpec {
  fileId: string;
  /** Полный row-selector (с учётом "entry::" для ZIP) — контекст, либо сам предпросматриваемый путь. */
  rowSelector: string;
  /** Задан — предпросмотр значения колонки (относительно rowSelector); не задан — предпросмотр самого rowSelector. */
  expr?: string;
}

export interface ExpressionPreviewResult {
  matchCount: number;
  samples: string[];
}

/** Предпросмотр XPath/JSONPath-выражения в builder'е — без сохранения источника. */
export function useExpressionPreview(spec: ExpressionPreviewSpec | null) {
  return useQuery<ExpressionPreviewResult>({
    queryKey: ['datasets', 'expression-preview', spec?.fileId, spec?.rowSelector, spec?.expr],
    queryFn: () =>
      apiClient.post(`/datasets/files/${spec!.fileId}/expression-preview`,
        { rowSelector: spec!.rowSelector, expr: spec!.expr }).then(r => r.data),
    enabled: !!spec && !!spec.rowSelector.trim(),
    retry: false,
  });
}

export function useDeleteDataSetSource() {
  const qc = useQueryClient();
  return useMutation<void, Error, { id: string }>({
    mutationFn: ({ id }) => apiClient.delete(`/datasets/sources/${id}`).then(() => undefined),
    onSuccess: () => invalidateSources(qc),
  });
}

/** Копия источника (тот же locator/колонки/Filter/Transformation/Sort) — доступна для любого формата. */
export function useDuplicateDataSetSource() {
  const qc = useQueryClient();
  // name задаёт диалог (issue #717): два источника различимы в селекторе привязки только именем,
  // поэтому имя копии — решение пользователя, а не автоматический суффикс.
  return useMutation<DataSetSource, Error, { id: string; name?: string }>({
    mutationFn: ({ id, name }) => apiClient.post(`/datasets/sources/${id}/duplicate`, { name }).then(r => r.data),
    onSuccess: () => invalidateSources(qc),
  });
}

// ── PDF-источники — Extraction через распознавание, не XPath/JSONPath-builder ──────────

export function useCreatePdfSource() {
  const qc = useQueryClient();
  // ГОСТ-профиль (issue #38) ставит профиль на набор и возвращает 204 (null — источников не создаёт,
  // они кандидаты после распознавания); «Счёт» — 200 + источник-шапка.
  return useMutation<DataSetSource | null, Error, {
    fileId: string; name: string; tags?: string[] | null;
    profile: string; // один из GET /recognition-profiles/pdf; умолчания у сервера нет (issue #1075)
  }>({
    mutationFn: ({ fileId, ...data }) =>
      apiClient.post(`/datasets/files/${fileId}/pdf-sources`, data).then(r => r.data ?? null),
    onSuccess: () => invalidateSources(qc),
  });
}

/**
 * Распознавание ГОСТ-комплекта на уровне НАБОРА (issue #38): пишет сырьё (Grouping), источников не
 * создаёт. confirm=true — подтверждение перезаписи ручной корректировки разбиения (без него 409).
 * Возвращает 202 + { jobId } (фоновая задача). Результат подтянет useActiveJobs при завершении.
 */
export function useRecognizeFile() {
  const qc = useQueryClient();
  return useMutation<{ jobId?: string }, Error, { fileId: string; confirm?: boolean }>({
    mutationFn: ({ fileId, confirm }) =>
      apiClient.post(`/datasets/files/${fileId}/recognize`, undefined, { params: confirm ? { confirm: true } : undefined }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['jobs', 'active'] });
      invalidateSources(qc);
    },
  });
}

/**
 * Перераспознать ОДИН источник (issue #815) — то же действие, что «Распознать» в наборах, но адресно.
 *
 * Нужно там, где на устаревшие данные смотрят: в форме документа их видно, а файлового «Распознать
 * заново» оттуда предлагать нельзя — оно перезаписывает ручную корректировку разбиения всего набора.
 * ГОСТ-набор уходит в фоновую задачу (202 + jobId), счёт распознаётся синхронно; 409 — тот же
 * конфликт ручной правки, что и у файлового вызова.
 */
export function useRecognizeSource() {
  const qc = useQueryClient();
  return useMutation<{ jobId?: string }, Error, { sourceId: string; confirm?: boolean }>({
    mutationFn: ({ sourceId, confirm }) =>
      apiClient.post(`/datasets/sources/${sourceId}/recognize`, undefined,
        { params: confirm ? { confirm: true } : undefined }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['jobs', 'active'] });
      invalidateSources(qc);
      // Привязки везут копию источника (в т.ч. признак устаревания) — без этого чип «устарело»
      // остался бы висеть в форме документа до её перезакрытия. Синхронный путь (счёт) обновится
      // здесь, фоновый — по завершении задачи (useActiveJobs).
      qc.invalidateQueries({ queryKey: ['datasets', 'bindings'] });
    },
  });
}

/** 409 от /recognize — набор уже правился вручную, нужно явное подтверждение перезаписи. */
export function isManualGroupingConflict(err: unknown): boolean {
  return isConflict(err);
}

/** Почему распознавание не запустилось и стоит ли звать администратора. */
export interface RecognitionRefusal {
  message: string;
  /**
   * Отказ пришёл от предполётной проверки (422): распознавать некому — движки не настроены либо их
   * модель не принимает изображения. Тогда уместен совет «поменяйте модель в настройках»; при любом
   * другом отказе он отправил бы человека чинить не то, что сломано.
   */
  configurable: boolean;
}

/**
 * Разбор отказа НА ЗАПУСКЕ распознавания (issue #801). Возвращает null только для 409 — конфликта
 * ручной группировки, у которого свой диалог с вопросом.
 *
 * Общей функцией, потому что расходились именно копии: один обработчик знал про 409, другой про 422,
 * и всё, чего не знал каждый, проваливалось молча. Текст и код даёт сервер — своя копия правила
 * разъехалась бы с серверной (урок бейджа «не участвует», #797).
 */
export function recognitionRefusal(err: unknown): RecognitionRefusal | null {
  const resp = (err as { response?: { status?: number; data?: { error?: string; code?: string } } })?.response;
  if (resp?.status === 409) return null;
  if (resp?.status === 422)
    return { message: resp.data?.error ?? 'Распознавание сейчас недоступно.', configurable: true };
  return {
    message: resp?.data?.error
      ?? (err instanceof Error ? err.message : 'Не удалось запустить распознавание.'),
    configurable: false,
  };
}

// ── Редактор разбиения PDF — на уровне НАБОРА (issue #38, fileId) ────────

export function useFilePages(fileId: string | null) {
  return useQuery<GostGrouping>({
    queryKey: ['datasets', 'files', fileId, 'pages'],
    queryFn: () => apiClient.get(`/datasets/files/${fileId}/pages`).then(r => r.data),
    enabled: !!fileId,
  });
}

/** Миниатюра страницы (PNG) — низкое DPI, только чтобы узнать документ глазами, не OCR. */
export async function loadPageThumbnailUrl(fileId: string, pageIndex: number): Promise<string> {
  const response = await apiClient.get(`/datasets/files/${fileId}/pages/${pageIndex}/thumbnail`, {
    responseType: 'blob',
  });
  return URL.createObjectURL(response.data as Blob);
}

/** Крупный просмотр листа (PNG повышенного DPI) — чтобы прочитать штамп/содержимое глазами. */
export async function loadPageImageUrl(fileId: string, pageIndex: number, dpi = 200): Promise<string> {
  const response = await apiClient.get(`/datasets/files/${fileId}/pages/${pageIndex}/thumbnail`, {
    params: { dpi },
    responseType: 'blob',
  });
  return URL.createObjectURL(response.data as Blob);
}

export function useApplyGrouping(fileId: string) {
  const qc = useQueryClient();
  return useMutation<GostGrouping, Error, GostGroupingGroup[]>({
    mutationFn: (groups) =>
      apiClient.put(`/datasets/files/${fileId}/grouping`, { groups }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['datasets', 'files', fileId, 'pages'] });
      invalidateSources(qc);
    },
  });
}

/**
 * Вырезать документы заново по текущему разбиению (issue #1534) — когда частей нет в хранилище.
 * Разбиение не меняется; меняются пути частей и строки источников-проекций.
 */
export function useRecutGrouping(fileId: string) {
  const qc = useQueryClient();
  return useMutation<GostGrouping, unknown, void>({
    mutationFn: () => apiClient.post(`/datasets/files/${fileId}/grouping/recut`).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['datasets', 'files', fileId, 'pages'] });
      invalidateSources(qc);
    },
  });
}

/** Лёгкая установка тэгов документа (тип таблицы) — без пересборки разбиения. */
export function useSetDocumentTags(fileId: string) {
  const qc = useQueryClient();
  return useMutation<GostGrouping, unknown, { firstPageIndex: number; tags: string[] }>({
    mutationFn: ({ firstPageIndex, tags }) =>
      apiClient.put(`/datasets/files/${fileId}/document-tags`, { firstPageIndex, tags }).then(r => r.data),
    onSuccess: () => { qc.invalidateQueries({ queryKey: ['datasets', 'files', fileId, 'pages'] }); },
  });
}

/** Привязка профиля распознавания к группе листов (issue #410); profileId=null снимает привязку. */
export function useSetDocumentProfile(fileId: string) {
  const qc = useQueryClient();
  return useMutation<GostGrouping, unknown, { firstPageIndex: number; profileId: string | null }>({
    mutationFn: ({ firstPageIndex, profileId }) =>
      apiClient.put(`/datasets/files/${fileId}/document-profile`, { firstPageIndex, profileId }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['datasets', 'files', fileId, 'pages'] });
      qc.invalidateQueries({ queryKey: ['datasets', 'source-candidates', fileId] });
    },
  });
}

/** Профили распознавания НАБОРА (issue #412): {вид: id профиля}; null снимает привязку вида. */
export function useSetFileRecognitionProfiles(fileId: string) {
  const qc = useQueryClient();
  return useMutation<void, Error, Record<string, string | null>>({
    mutationFn: (profiles) =>
      apiClient.put(`/datasets/files/${fileId}/recognition-profiles`, { profiles }).then(() => undefined),
    onSuccess: () => { invalidateSources(qc); },
  });
}

/** Точечное перераспознавание ОДНОГО документа (не всего альбома) — фоновая задача, 202+jobId. */
export function useRecognizeDocument(fileId: string) {
  const qc = useQueryClient();
  return useMutation<{ jobId?: string }, unknown, number>({
    mutationFn: (firstPageIndex) =>
      apiClient.post(`/datasets/files/${fileId}/recognize-document`, { firstPageIndex }).then(r => r.data),
    onSuccess: () => { qc.invalidateQueries({ queryKey: ['jobs', 'active'] }); },
  });
}

/** Распознать таблицу помеченного документа (спецификация/кабельный журнал) → отдельный табличный источник. */
export function useRecognizeDocumentTable(fileId: string) {
  const qc = useQueryClient();
  return useMutation<{ jobId?: string }, unknown, number>({
    mutationFn: (firstPageIndex) =>
      apiClient.post(`/datasets/files/${fileId}/recognize-table`, { firstPageIndex }).then(r => r.data),
    onSuccess: () => { qc.invalidateQueries({ queryKey: ['jobs', 'active'] }); },
  });
}

// ── Скачать оригинальный файл ─────────────────────────────────────────────────

export async function downloadDataSetFile(id: string, name: string) {
  const response = await apiClient.get(`/datasets/files/${id}/download`, { responseType: 'blob' });
  const contentDisposition = response.headers['content-disposition'] as string | undefined;
  const filename = filenameFromContentDisposition(contentDisposition, name);
  saveBlob(response.data as Blob, filename);
}

/** Выгрузка ВСЕХ строк источника (после обработки) в spreadsheet и скачивание в браузере. */
/**
 * Выгрузка источника файлом. Отказ ПЕРЕБРАСЫВАЕТСЯ — вызывающий обязан его показать: сервер
 * отказывает выгрузке с битой настройкой источника (issue #966), и молча не скачавшийся файл
 * выглядит как «ничего не произошло».
 */
export async function exportDataSetSource(sourceId: string, format: 'xlsx' | 'xls' | 'csv') {
  const response = await withBlobErrorBody(apiClient.get(`/datasets/sources/${sourceId}/export`, {
    params: { format }, responseType: 'blob',
  }));
  const contentDisposition = response.headers['content-disposition'] as string | undefined;
  const filename = filenameFromContentDisposition(contentDisposition, `export.${format}`);
  saveBlob(response.data as Blob, filename);
}

// ── Все доступные файлы для комплекта (System+Construction+Section+Set) ───────

export function useAvailableDataSetFiles(setId: string) {
  return useQuery<DataSetFile[]>({
    queryKey: ['datasets', 'available', setId],
    queryFn: () =>
      apiClient.get('/datasets/available', { params: { setId } }).then(r => r.data),
    enabled: !!setId,
  });
}

// ── Предпросмотр ──────────────────────────────────────────────────────────────

export function usePreviewDataSetSource(sourceId: string | null, maxRows = 50) {
  return useQuery<DataSetPreview>({
    queryKey: ['datasets', 'preview', sourceId, maxRows],
    queryFn: () =>
      apiClient.get(`/datasets/sources/${sourceId}/preview`, { params: { maxRows } })
        .then(r => r.data),
    enabled: !!sourceId,
  });
}

// ── Авто-маппинг ──────────────────────────────────────────────────────────────

export function useAutoMapDataSetSource() {
  return useMutation<
    { mapping: Record<string, string> },
    Error,
    { sourceId: string; fields: { key: string; title: string }[] }
  >({
    mutationFn: ({ sourceId, fields }) =>
      apiClient.post(`/datasets/sources/${sourceId}/auto-map`, { fields }).then(r => r.data),
  });
}

// ── Привязки (владелец — единый DomainObject: документ или запись общих данных) ──

function ownerKey(owner: DataSetBindingOwner) {
  return [owner.ownerId ?? null] as const;
}

function refreshDataSetBindings(qc: ReturnType<typeof useQueryClient>, owner?: DataSetBindingOwner) {
  const scope = owner ? ownerKey(owner) : [];
  // Реквизиты и updatedAt прежние. Привязки сохраняют блокировку полей до прихода нового списка.
  void qc.resetQueries({ queryKey: [...resolutionDiagnosticsPrefix, ...scope] });
  const bindings = { queryKey: ['datasets', 'bindings', ...scope] };
  void qc.cancelQueries(bindings).then(() => qc.invalidateQueries(bindings));
  if (owner) void invalidateQualityMaterials(qc, owner.ownerId);
}

export function useListDataSetBindings(owner: DataSetBindingOwner) {
  return useQuery<DataSetBinding[]>({
    queryKey: ['datasets', 'bindings', ...ownerKey(owner)],
    queryFn: ({ signal }) =>
      apiClient.get('/datasets/bindings', { params: owner, signal }).then(r => r.data),
    enabled: !!owner.ownerId,
  });
}

export function useCreateDataSetBinding() {
  const qc = useQueryClient();
  return useMutation<DataSetBinding, Error, DataSetBindingOwner & {
    sourceId: string;
    targetFieldKey?: string | null;
    mapping?: Record<string, string>;
  }>({
    mutationFn: (data) =>
      apiClient.post('/datasets/bindings', data).then(r => r.data),
    onSuccess: (_, owner) => refreshDataSetBindings(qc, owner),
  });
}

export function useUpdateDataSetBinding() {
  const qc = useQueryClient();
  return useMutation<DataSetBinding, Error, DataSetBindingOwner & {
    id: string;
    targetFieldKey?: string | null;
    mapping?: Record<string, string>;
  }>({
    mutationFn: ({ id, targetFieldKey, mapping }) =>
      apiClient.put(`/datasets/bindings/${id}`, { targetFieldKey, mapping }).then(r => r.data),
    onSuccess: (_, owner) => refreshDataSetBindings(qc, owner),
  });
}

export function usePreviewDataSetBindings(owner: DataSetBindingOwner) {
  return useQuery<DataSetBindingPreviewResult[]>({
    queryKey: ['datasets', 'bindings-preview', ...ownerKey(owner)],
    queryFn: () =>
      apiClient.get('/datasets/bindings/preview', { params: owner }).then(r => r.data),
    enabled: false,
  });
}

export function useDeleteDataSetBinding() {
  const qc = useQueryClient();
  return useMutation<void, Error, DataSetBindingOwner & { id: string }>({
    mutationFn: ({ id }) => apiClient.delete(`/datasets/bindings/${id}`).then(() => undefined),
    onSuccess: (_, owner) => refreshDataSetBindings(qc, owner),
  });
}
