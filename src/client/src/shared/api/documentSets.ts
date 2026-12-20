import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import { hasPermission, NO_ACCESS, useAccess } from './access';
import { invalidatePlans } from './plans';
import type { DocumentSet, DocumentInstance, DocumentSearchResult } from './types';
import { filenameFromContentDisposition, saveBlob } from './attachments';
import { openInNewTab, TabBlocked } from '@/shared/ui/viewer/openInNewTab';
import type { Recipient } from './subscriptions';
import { invalidateQualityMaterials } from './qualityDocs';

/** Поиск документов по всем комплектам (имя документа/типа + текст реквизитов). Пустой q → без запроса. */
export function useSearchDocuments(q: string, constructionId?: string) {
  return useQuery({
    queryKey: ['document-search', q.trim(), constructionId ?? null],
    queryFn: () =>
      apiClient.get<DocumentSearchResult[]>('/document-sets/search', {
        params: { q: q.trim(), ...(constructionId ? { constructionId } : {}) },
      }).then(r => r.data),
    enabled: q.trim().length > 0,
  });
}

export function useGetAvailableInstances(setId: string | undefined) {
  return useQuery({
    queryKey: ['document-sets', setId, 'available-instances'],
    queryFn: () =>
      apiClient.get<DocumentInstance[]>(`/document-sets/${setId}/available-instances`).then(r => r.data),
    enabled: !!setId,
  });
}

export function useGetDocumentSet(id: string | undefined, { subscribed = true }: { subscribed?: boolean } = {}) {
  return useQuery({
    queryKey: ['document-sets', id],
    queryFn: () => apiClient.get<DocumentSet>(`/document-sets/${id}`).then((r) => r.data),
    enabled: !!id,
    subscribed,
  });
}

export function useAddDocumentToSet() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, documentTypeId }: { setId: string; documentTypeId: string }) =>
      apiClient
        .post<DocumentInstance>(`/document-sets/${setId}/documents`, { documentTypeId })
        .then((r) => r.data),
    onSuccess: (_d, { setId }) => qc.invalidateQueries({ queryKey: ['document-sets', setId] }),
  });
}

/** Предупреждение о воздействии копирования/переноса на ссылки (issue #283). */
export interface CopyWarning { kind: string; label: string; count: number; names: string[] }

/** Dry-run: что затронет копирование в целевой комплект — для превью в диалоге ДО подтверждения. */
export function usePreviewCopyDocument(setId: string, instanceId: string | undefined, targetSetId: string | undefined) {
  return useQuery({
    queryKey: ['copy-preview', instanceId, targetSetId],
    enabled: !!instanceId && !!targetSetId,
    queryFn: () =>
      apiClient
        .post<CopyWarning[]>(`/document-sets/${setId}/documents/${instanceId}/copy/preview`, { targetSetId })
        .then((r) => r.data),
  });
}

export function useCopyDocument() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId, targetSetId }: { setId: string; instanceId: string; targetSetId: string }) =>
      apiClient
        .post<{ instance: DocumentInstance; warnings: CopyWarning[] }>(
          `/document-sets/${setId}/documents/${instanceId}/copy`, { targetSetId })
        .then((r) => r.data),
    onSuccess: (_d, { targetSetId }) => qc.invalidateQueries({ queryKey: ['document-sets', targetSetId] }),
  });
}

/** Превью переноса: затронутые ссылки + имена объектов, из-за которых перенос заблокирован (#283). */
export interface MovePreview { warnings: CopyWarning[]; blockedBy: string[] }

export function usePreviewMoveDocument(setId: string, instanceId: string | undefined, targetSetId: string | undefined) {
  return useQuery({
    queryKey: ['move-preview', instanceId, targetSetId],
    enabled: !!instanceId && !!targetSetId,
    queryFn: () =>
      apiClient
        .post<MovePreview>(`/document-sets/${setId}/documents/${instanceId}/move/preview`, { targetSetId })
        .then((r) => r.data),
  });
}

export function useMoveDocument() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId, targetSetId }: { setId: string; instanceId: string; targetSetId: string }) =>
      apiClient
        .post<{ instance: DocumentInstance; warnings: CopyWarning[] }>(
          `/document-sets/${setId}/documents/${instanceId}/move`, { targetSetId })
        .then((r) => r.data),
    onSuccess: (_d, { setId, targetSetId }) => {
      qc.invalidateQueries({ queryKey: ['document-sets', setId] });
      qc.invalidateQueries({ queryKey: ['document-sets', targetSetId] });
      // Выпущенный документ уехал в другой комплект — проценты обоих изменились (#796).
      invalidatePlans(qc);
      // CSV может ссылаться на этот документ по ID, а версия реестра осталась прежней.
      void invalidateQualityMaterials(qc);
    },
  });
}

export function useDuplicateDocumentInstance() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId }: { setId: string; instanceId: string }) =>
      apiClient
        .post<DocumentInstance>(`/document-sets/${setId}/documents/${instanceId}/duplicate`)
        .then((r) => r.data),
    onSuccess: (_d, { setId }) => qc.invalidateQueries({ queryKey: ['document-sets', setId] }),
  });
}

export function useRenameDocumentInstance() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId, name }: { setId: string; instanceId: string; name: string }) =>
      apiClient
        .put<DocumentInstance>(`/document-sets/${setId}/documents/${instanceId}/name`, { name })
        .then((r) => r.data),
    onSuccess: (_d, { setId }) => qc.invalidateQueries({ queryKey: ['document-sets', setId] }),
  });
}

export function useDeleteDocumentInstance() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId }: { setId: string; instanceId: string }) =>
      apiClient.delete(`/document-sets/${setId}/documents/${instanceId}`).then(() => setId),
    onSuccess: (_setId, { setId }) => {
      qc.invalidateQueries({ queryKey: ['document-sets', setId] });
      invalidatePlans(qc);   // удалили выпущенный — закрытых позиций стало меньше (#796)
      void invalidateQualityMaterials(qc);
    },
  });
}

export function useUpdateRequisites() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId, requisites }: { setId: string; instanceId: string; requisites: Record<string, unknown> }) =>
      apiClient
        .put<DocumentInstance>(`/document-sets/${setId}/documents/${instanceId}/requisites`, requisites)
        .then((r) => r.data),
    onSuccess: (saved, { setId, instanceId }) => {
      // Вкладка генерации может открыться раньше повторного чтения комплекта.
      qc.setQueryData<DocumentSet>(['document-sets', setId], set => set && {
        ...set,
        instances: set.instances.map(instance => instance.id === saved.id && instance.updatedAt <= saved.updatedAt
          ? saved : instance),
      });
      qc.invalidateQueries({ queryKey: ['document-sets', setId] });
      // И расхождения значений с типом (issue #644): их показывает форма прямо у полей, а считает
      // сервер по СОХРАНЁННЫМ данным — без сброса подсказка висела бы на уже исправленном поле.
      qc.invalidateQueries({ queryKey: ['instance-audit', instanceId] });
      // Документ может служить источником реквизитов и материалов другого акта.
      void invalidateQualityMaterials(qc);
    },
  });
}


export function useSetDocumentTemplate() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId, templateId }: { setId: string; instanceId: string; templateId: string | null }) =>
      apiClient
        .put<DocumentInstance>(`/document-sets/${setId}/documents/${instanceId}/template`, { templateId })
        .then((r) => r.data),
    onSuccess: (_d, { setId }) => qc.invalidateQueries({ queryKey: ['document-sets', setId] }),
  });
}

/** Набор выбранных шаблонов для мульти-генерации — templateIds = массив id (пусто → один дефолт). */
/**
 * Выбор шаблонов документа. Пустой выбор уходит пустым МАССИВОМ, а не null: axios при `null` тело не
 * шлёт вовсе, и адрес отвечал 415 — снятие последней галки молча не сохранялось, а оптимистичная галка
 * это прятала (поймано живым прогоном PR #1963). Сервер пишет пустой выбор как null сам.
 */
export function useSetDocumentTemplates() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId, templateIds }: { setId: string; instanceId: string; templateIds: string[] }) =>
      apiClient
        .put<DocumentInstance>(`/document-sets/${setId}/documents/${instanceId}/templates`, templateIds)
        .then((r) => r.data),
    onSuccess: (_d, { setId }) => qc.invalidateQueries({ queryKey: ['document-sets', setId] }),
  });
}

/** Переопределения значений параметров шаблона на документе — params = объект {idШаблона:{имя:значение}}
 *  (ключ — шаблон типа документа, иначе 400). «Нет переопределений» уходит пустым объектом, а не null —
 *  по той же причине, что у выбора: без тела адрес отвечает 415. */
export function useSetDocumentTemplateParams() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, instanceId, params }: { setId: string; instanceId: string; params: Record<string, unknown> | null }) =>
      apiClient
        .put<DocumentInstance>(`/document-sets/${setId}/documents/${instanceId}/template-params`, params ?? {})
        .then((r) => r.data),
    onSuccess: (_d, { setId }) => qc.invalidateQueries({ queryKey: ['document-sets', setId] }),
  });
}

/** Задаёт порядок документов в комплекте (для сборки) — orderedIds в нужном порядке. */
export function useReorderInstances() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ setId, orderedIds }: { setId: string; orderedIds: string[] }) =>
      apiClient.put<DocumentSet>(`/document-sets/${setId}/documents/order`, orderedIds).then(r => r.data),
    onSuccess: (_d, { setId }) => qc.invalidateQueries({ queryKey: ['document-sets', setId] }),
  });
}

/** Отправка собранного комплекта на заданные адреса (подписчики + произвольные), фоновая задача. */
/**
 * Кому уйдёт письмо по этому комплекту: подписчики уровня плюс унаследованные сверху.
 *
 * ⚠️ Тот же список отдаёт `/subscriptions/recipients`, и диалог брал его оттуда — но тот адрес
 * закрыт правом «управлять аудиторией уведомлений», которого у отправителя может не быть. Выходило,
 * что право рассылки выдали, а блок подписчиков молча пуст: 403 съедался умолчанием, и отказ
 * выглядел как «подписчиков нет» (нашло ревью PR #991). Здесь адрес модуля и то же право, что и у
 * самой отправки.
 */
export function useSetEmailRecipients(setId: string, enabled = true) {
  return useQuery({
    queryKey: ['document-sets', setId, 'email-recipients'],
    queryFn: () => apiClient.get<Recipient[]>(`/document-sets/${setId}/email/recipients`).then(r => r.data),
    enabled,
  });
}

export function useEmailSet() {
  return useMutation({
    mutationFn: ({ setId, to, subject, body }: { setId: string; to: string[]; subject?: string; body?: string }) =>
      apiClient.post<{ jobId: string }>(`/document-sets/${setId}/email`, { to, subject, body }).then(r => r.data),
  });
}

/** Отправка отдельного документа (его сгенерированных PDF) на заданные адреса, фоновая задача. */
export function useEmailDocument() {
  return useMutation({
    mutationFn: ({ setId, instanceId, to, subject, body }: { setId: string; instanceId: string; to: string[]; subject?: string; body?: string }) =>
      apiClient.post<{ jobId: string }>(`/document-sets/${setId}/documents/${instanceId}/email`, { to, subject, body }).then(r => r.data),
  });
}

/** Запускает сборку комплекта в один PDF (фоновая задача). instanceIds — подмножество или пусто (весь). */
export function useAssembleSet() {
  return useMutation({
    mutationFn: ({ setId, instanceIds }: { setId: string; instanceIds?: string[] }) =>
      apiClient.post<{ jobId: string }>(`/document-sets/${setId}/assemble`,
        { instanceIds: instanceIds && instanceIds.length ? instanceIds : null }).then(r => r.data),
  });
}

export interface DocumentSetOutputInfo { generatedAt: string; format: string; }

/** Метаданные собранного комплекта (null, если ещё не собран). refetchInterval — для слежения во время сборки. */
export function useDocumentSetOutput(setId: string | undefined, refetchInterval: number | false = false) {
  return useQuery({
    queryKey: ['document-sets', setId, 'output'],
    queryFn: () =>
      apiClient.get<DocumentSetOutputInfo>(`/document-sets/${setId}/output`)
        .then(r => r.data)
        .catch(err => { if (err?.response?.status === 404) return null; throw err; }),
    enabled: !!setId,
    refetchInterval,
  });
}

export async function downloadSetOutput(setId: string, fallbackName = 'Комплект') {
  const response = await apiClient.get(`/document-sets/${setId}/output/download`, { responseType: 'blob' });
  saveBlob(response.data as Blob, `${fallbackName}.pdf`);
}

export function useGenerateDocument() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ instanceId }: { instanceId: string; setId: string }) =>
      apiClient
        .post<{ id: string; blobPath: string; format: string }>(`/generate/${instanceId}`, { format: 'Pdf' })
        .then((r) => r.data),
    onSuccess: (_d, { setId }) => {
      qc.invalidateQueries({ queryKey: ['document-sets', setId] });
      // Документ стал выпущенным — процент готовности по плану вырос (issue #796).
      invalidatePlans(qc);
    },
  });
}

export async function downloadGeneratedFile(instanceId: string, templateId?: string | null) {
  const path = templateId ? `/generate/download/${instanceId}/${templateId}/pdf` : `/generate/download/${instanceId}/pdf`;
  const response = await apiClient.get(path, {
    responseType: 'blob',
  });
  // Имя формирует бэкенд (имя документа + суффикс-шаблон, спецсимволы → _), достаём из Content-Disposition.
  const filename = filenameFromContentDisposition(response.headers['content-disposition'], 'document.pdf');
  saveBlob(response.data as Blob, filename);
}

export interface ResolutionDiagnostic {
  severity: 'error' | 'warning';
  path: string;
  message: string;
  /**
   * Вид проблемы (issue #332): "leftover-ref" — висячая ссылка (цель удалена), "ref-depth-limit" —
   * ссылка цела, но резолвер до неё не дошёл (issue #723), "missing-required" — пустое обязательное.
   */
  code?: string;
  field?: { key: string | null; isExternal: boolean; requisitePath?: string | null } | null;
}

export const resolutionDiagnosticsPrefix = ['resolution-diagnostics'] as const;
export const resolutionDiagnosticsKey = (instanceId: string) => [...resolutionDiagnosticsPrefix, instanceId] as const;

/**
 * Панель «Проверить ссылки» и индикаторы полей читают общий кэш диагностики (issue #332).
 * Ключ включает время изменения экземпляра: ответ на запрос до сохранения относится
 * к прежним реквизитам и не должен публиковаться для новых. Фоновый запрос допустим с правом генерации.
 */
export function useResolutionDiagnostics({ id, updatedAt }: Pick<DocumentInstance, 'id' | 'updatedAt'>, enabled: boolean) {
  const { data: access = NO_ACCESS } = useAccess(enabled);
  // PUT может вернуть 100-нс долю секунды. После чтения из PostgreSQL остаются микросекунды.
  const revision = updatedAt?.replace(/(\.\d{6})\d(?=[Z+-])/u, (_, micros: string) => micros.replace(/\.?0+$/u, ''));
  return useQuery({
    queryKey: [...resolutionDiagnosticsKey(id), revision],
    queryFn: ({ signal }) => validateResolution(id, signal),
    enabled: enabled && hasPermission(access, 'id.document.generate'),
    staleTime: 30_000,
  });
}

/**
 * Пути неразрешённых ссылок из диагностики — для пометки полей. Оба вида: цель удалена
 * (leftover-ref) и резолвер не дошёл (ref-depth-limit, issue #723). Причины разные, а поле в обоих
 * случаях показывает не то, что в нём должно быть, — значит помечаем.
 */
/*
 * НЕ входят сюда сознательно (issue #759, где этот фильтр впервые заработал — до него сервер не
 * отдавал `code`, и набор не значил ничего):
 *
 * - `quality-out-of-scope` (#733). Кандидат по букве правила выше, но плитка несёт НОТУ
 *   «целевой объект не найден или удалён», а он на месте — просто вне области видимости комплекта.
 *   Пометить его этой плиткой значит объяснить человеку неправду и послать искать пропажу. Нужен
 *   свой текст ноты, а это решение #733.
 * - `source-field-empty` (#762). Не битая ссылка вовсе: документ-источник цел, поле в нём ещё не
 *   заполнили. Это незаконченная работа, и она уже сказана предупреждением в панели.
 */
const BROKEN_REF_CODES = new Set(['leftover-ref', 'ref-depth-limit']);

export function brokenRefPaths(diagnostics: ResolutionDiagnostic[] | undefined): Set<string> {
  return new Set((diagnostics ?? []).filter(d => BROKEN_REF_CODES.has(d.code ?? '')).map(d => d.path));
}

export type PreviewResult =
  | { kind: 'pdf'; blob: Blob }
  | { kind: 'no-template' }
  | { kind: 'error'; message: string };

/**
 * Живой предпросмотр документа (issue #193): POST текущих (несохранённых) реквизитов →
 * эфемерный PDF по дефолтному шаблону. Успех → байты PDF (их показывает просмотрщик, issue #1493);
 * нет шаблона / ошибка → маркер.
 * Ответ приходит как blob (и PDF, и JSON-статус) — различаем по content-type.
 */
export async function previewDocument(instanceId: string, requisites: unknown): Promise<PreviewResult> {
  async function parseJsonBlob(b: Blob): Promise<PreviewResult> {
    try {
      const j = JSON.parse(await b.text());
      if (j.noTemplate) return { kind: 'no-template' };
      return { kind: 'error', message: j.error ?? 'Ошибка предпросмотра' };
    } catch { return { kind: 'error', message: 'Ошибка предпросмотра' }; }
  }
  try {
    const res = await apiClient.post(`/generate/preview/${instanceId}`, requisites, { responseType: 'blob' });
    const ct = String(res.headers['content-type'] ?? '');
    if (ct.includes('application/pdf')) return { kind: 'pdf', blob: res.data as Blob };
    return await parseJsonBlob(res.data as Blob);
  } catch (e: unknown) {
    const data = (e as { response?: { data?: unknown } })?.response?.data;
    if (data instanceof Blob) return await parseJsonBlob(data);
    return { kind: 'error', message: e instanceof Error ? e.message : 'Ошибка предпросмотра' };
  }
}

/**
 * Аудит одного документа (issue #352): расхождения его данных с текущей схемой.
 *
 * `staleTime` по умолчанию нулевой — модалка исправлений открывается по требованию и обязана
 * показывать сегодняшнее состояние. Форма реквизитов (issue #644) читает тот же запрос, но живёт
 * смонтированной: с нулевым временем жизни она перезапрашивала бы аудит на каждый возврат фокуса в
 * окно, а это два полных чтения справочников на запрос. Поэтому там время жизни задаётся явно.
 */
export function useAuditInstance(
  setId: string, instanceId: string | undefined, enabled: boolean, staleTime = 0) {
  return useQuery({
    queryKey: ['instance-audit', instanceId],
    enabled: !!instanceId && enabled,
    staleTime,
    queryFn: () => apiClient
      .get<import('./documentTypes').AuditFinding[]>(`/document-sets/${setId}/documents/${instanceId}/audit`)
      .then(r => r.data),
  });
}

/** Применение исправлений к ЭТОМУ документу (issue #352) — юзер лечит свой документ без админа. */
export function useApplyInstanceAuditFixes(setId: string, instanceId: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (fixes: { action: 'remove' | 'rename' | 'coerce'; path: string; targetKey?: string }[]) =>
      apiClient.post<import('./documentTypes').ApplyAuditFixesResult>(
        `/document-sets/${setId}/documents/${instanceId}/audit/apply`, { fixes }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['instance-audit', instanceId] });
      qc.invalidateQueries({ queryKey: ['document-sets', setId] });
      void invalidateQualityMaterials(qc);
    },
  });
}

/** Проверяет разрешение ссылок экземпляра «по требованию» (warning/error). */
export async function validateResolution(instanceId: string, signal?: AbortSignal): Promise<ResolutionDiagnostic[]> {
  const r = await apiClient.get<ResolutionDiagnostic[]>(`/generate/validate/${instanceId}`, { signal });
  return r.data;
}

/** Скачивает ZIP (template.typ + data.json + typeblocks.typ + userlib.typ) для отладки шаблона. */
export async function downloadDebugBundle(instanceId: string) {
  const response = await apiClient.get(`/generate/debug-bundle/${instanceId}`, {
    responseType: 'blob',
  });
  saveBlob(response.data as Blob, `typst-debug-${instanceId}.zip`);
}

/**
 * Готовый PDF документа во вкладке (issue #1493): окно — сразу, в обработчике нажатия, байты — по
 * готовности, ссылка отзывается с отсрочкой (`openInNewTab`). Отказ загрузки называет сама вкладка;
 * вкладку не дали открыть — отказ `TabBlocked` уходит вызывающему: сказать об этом, кроме него, некому.
 */
export function previewGeneratedFile(instanceId: string, templateId?: string | null): Promise<void> {
  const path = templateId ? `/generate/download/${instanceId}/${templateId}/pdf` : `/generate/download/${instanceId}/pdf`;
  return openInNewTab(() => apiClient.get<Blob>(path, { responseType: 'blob' }).then(r => r.data))
    .catch((e: unknown) => { if (e instanceof TabBlocked) throw e; /* иначе вкладка уже сказала, что файл не открыт */ });
}
