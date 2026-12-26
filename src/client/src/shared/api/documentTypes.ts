import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import { TYPEBLOCKS_KEY } from './typstUserLib';
import type { DocumentType, DocumentTypeKind } from './types';
import type { TypstRender } from './schema';
import { reportDetailsSchemaKey } from './workReports';
import { invalidateQualityMaterials } from './qualityDocs';

/** Старые ответы не содержат полей, у общего редактора сервер возвращает null. */
export interface OwnDoorTypeFields {
  ownDoorCode?: string | null;
  ownDoorRootId?: string | null;
}

/** Проблема сборки Typst-блоков (issue #309, фаза 2). Глобальна: `typeId` — где живёт блок. */
export interface TypstBlockProblem {
  severity: 'error' | 'warning';
  code: 'cycle' | 'duplicate-fn' | 'reserved-fn' | 'syntax' | 'checker-unavailable';
  message: string;
  typeId: string | null;
  typeName: string | null;
  variantName: string | null;
  fnName: string | null;
  line: number | null;
}

/** Проверка сборки всех Typst-блоков с draft-overlay текущего типа (тело = его черновик renders). */
export function useValidateTypstBlocks() {
  return useMutation({
    mutationFn: ({ typeId, renders }: { typeId: string; renders: TypstRender[] }) =>
      apiClient.post<TypstBlockProblem[]>(`/document-types/${typeId}/validate-typst-blocks`, renders).then(r => r.data),
  });
}

export function useListDocumentTypes(kind?: DocumentTypeKind, enabled = true) {
  return useQuery({
    queryKey: ['document-types', kind ?? 'all'],
    enabled,
    queryFn: () =>
      apiClient
        .get<DocumentType[]>('/document-types', { params: kind ? { kind } : undefined })
        .then(r => r.data),
  });
}

/**
 * Один тип по идентификатору — схема полей (право `core.types.read`). Ключ под общим `document-types`:
 * правка схемы сбрасывает и его, и открытая форма записи видит дописанное поле без перезагрузки.
 *
 * Схема меняется редко, а форма записи перемонтируется на каждую запись: без срока свежести каждый
 * следующий счёт очереди и каждый возврат во вкладку читали бы её заново (ревью PR #1506).
 */
export function useDocumentType(id: string | null | undefined) {
  return useQuery({
    queryKey: ['document-types', 'one', id],
    queryFn: () => apiClient.get<DocumentType>(`/document-types/${id}`).then(r => r.data),
    enabled: !!id,
    staleTime: 5 * 60_000,
  });
}

export function useCreateDocumentType() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (payload: {
      name: string;
      code: string;
      kind: DocumentTypeKind;
      parentId?: string | null;
      schema: string;
      /** Владелец типа (ТЗ CORE-18) — обязателен: сервер отказывает без него. */
      module: string;
      isAbstract?: boolean;
    }) => apiClient.post<DocumentType>('/document-types', payload).then(r => r.data),
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ['document-types'] }),
      invalidateQualityMaterials(qc),
    ]),
  });
}

export function useUpdateDocumentType() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, name, code, parentId }: { id: string; name: string; code: string; parentId: string | null }) =>
      apiClient.put<DocumentType>(`/document-types/${id}`, { name, code, parentId }).then(r => r.data),
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ['document-types'] }),
      invalidateQualityMaterials(qc),
    ]),
  });
}

/**
 * Передать тип другому владельцу (ТЗ CORE-30). Владельца существующим типам расставила миграция
 * по явному списку, составленному по смыслу, — и справочник, заведённый человеком, мог оказаться
 * не у того владельца.
 */
export function useSetDocumentTypeOwner() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, module }: { id: string; module: string }) =>
      apiClient.put<DocumentType>(`/document-types/${id}/module`, { module }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['document-types'] }),
  });
}

export function useSetDocumentTypeAbstract() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, isAbstract }: { id: string; isAbstract: boolean }) =>
      apiClient.put<DocumentType>(`/document-types/${id}/abstract`, { isAbstract }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['document-types'] }),
  });
}

export function useSetDocumentTypeAllowsProxy() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, allowsProxy }: { id: string; allowsProxy: boolean }) =>
      apiClient.put<DocumentType>(`/document-types/${id}/allows-proxy`, { allowsProxy }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['document-types'] }),
  });
}

export function useSetDocumentTypeGroup() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, group }: { id: string; group: string | null }) =>
      apiClient.put<DocumentType>(`/document-types/${id}/group`, { group }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['document-types'] }),
  });
}

export interface DocumentTypeUsageReason { kind: string; label: string; count: number; names: string[] }
export interface DocumentTypeUsage { reasons: DocumentTypeUsageReason[]; inUse: boolean }

/** Использование типа документа (issue #275) — проактивно, почему тип нельзя удалить.
 *  Тот же набор проверок, что и guard удаления; `id` пуст → запрос отключён. */
export function useDocumentTypeUsage(id: string | undefined) {
  return useQuery({
    queryKey: ['document-type-usage', id],
    enabled: !!id,
    queryFn: () => apiClient.get<DocumentTypeUsage>(`/document-types/${id}/usage`).then(r => r.data),
  });
}

export interface AuditFinding { instanceId: string; instanceName: string; code: string; severity: string; path: string; message: string }
export interface DocumentTypeAuditReport { typeId: string; typeName: string; instanceCount: number; findings: AuditFinding[] }

/** Аудит типа (issue #348): расхождения данных существующих инстансов с текущей схемой. По требованию (enabled). */
export function useAuditDocumentType(id: string | undefined, enabled: boolean) {
  return useQuery({
    queryKey: ['document-type-audit', id],
    enabled: !!id && enabled,
    staleTime: 0,
    queryFn: () => apiClient.get<DocumentTypeAuditReport>(`/document-types/${id}/audit`).then(r => r.data),
  });
}

/** «coerce» — привести значение к объявленному типу поля (issue #643), только по команде человека. */
export interface AuditFix { instanceId: string; action: 'remove' | 'rename' | 'coerce'; path: string; targetKey?: string }
export interface AuditFixOutcome { instanceId: string; path: string; action: string; applied: boolean; reason?: string; oldValue?: string }
export interface ApplyAuditFixesResult { applied: number; skipped: number; outcomes: AuditFixOutcome[] }

/** Применение исправлений аудита (issue #350) — мутирует данные инстансов; инвалидирует отчёт и наборы. */
export function useApplyAuditFixes(typeId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (fixes: AuditFix[]) =>
      apiClient.post<ApplyAuditFixesResult>(`/document-types/${typeId}/audit/apply`, { fixes }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['document-type-audit', typeId] });
      qc.invalidateQueries({ queryKey: ['document-sets'] });
      void invalidateQualityMaterials(qc);
    },
  });
}

/**
 * Перенос ключа поля при переименовании его в схеме: данные инстансов (issue #357) и держатели
 * ключа вне данных — привязки наборов и шаблоны привязок (issue #737).
 */
export function useMigrateFieldKey(typeId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ oldKey, newKey }: { oldKey: string; newKey: string }) =>
      apiClient.post<{ migrated: number; bindings: number; templates: number }>(
        `/document-types/${typeId}/migrate-field-key`, { oldKey, newKey }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['document-type-audit', typeId] });
      qc.invalidateQueries({ queryKey: ['document-sets'] });
      // Ключи именно такие, как их заводят сами списки (datasets.ts / bindingTemplates.ts).
      // Промахнись мы мимо — панель привязок осталась бы с дореформенным ключом, и сохранение
      // из этой устаревшей формы вернуло бы старый ключ обратно, осиротив только что
      // починенную привязку.
      qc.invalidateQueries({ queryKey: ['datasets', 'bindings'] });
      qc.invalidateQueries({ queryKey: ['binding-templates'] });
      void invalidateQualityMaterials(qc);
    },
  });
}

export function useDeleteDocumentType() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => apiClient.delete(`/document-types/${id}`),
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ['document-types'] }),
      invalidateQualityMaterials(qc),
    ]),
  });
}

/**
 * Что случится с картой привязок, если сохранить черновик схемы (issue #584): изменится ли составной
 * ключ идентичности и сколько связок «материал → документ качества» это осиротит.
 *
 * Считает сервер — он же строит ключ на генерации. Спрашивать клиента значило бы предупреждать по
 * одному правилу, а ломать по другому.
 */
export interface IdentityImpact {
  changed: boolean;
  /** Компоненты ключа сейчас — в порядке склейки. */
  before: string[];
  /** Компоненты ключа после сохранения. */
  after: string[];
  /** Сколько связок перестанут находиться (либо все, либо ни одной — ключ у материалов общий). */
  affectedLinks: number;
}

export function useIdentityImpact() {
  return useMutation({
    mutationFn: ({ id, schema }: { id: string; schema: string }) =>
      apiClient.post<IdentityImpact>(`/document-types/${id}/identity-impact`, { schema }).then(r => r.data),
  });
}

export interface FieldKeyRename {
  oldKey: string;
  newKey: string;
}

export function useUpdateDocumentTypeSchema() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, schema, fieldKeyRenames }: { id: string; schema: string; fieldKeyRenames?: FieldKeyRename[] }) =>
      apiClient.put<DocumentType>(`/document-types/${id}/schema`, { schema, fieldKeyRenames }).then(r => r.data),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['document-types'] });
      qc.invalidateQueries({ queryKey: reportDetailsSchemaKey });
      // Typst-блоки живут в схеме, а собранный typeblocks.typ показывается отдельным экраном
      // (issue #770). Без сброса он остался бы дореформенным до истечения таймера — экран
      // противоречил бы редактору, из которого только что сохранили.
      qc.invalidateQueries({ queryKey: TYPEBLOCKS_KEY });
      void invalidateQualityMaterials(qc);
    },
  });
}
