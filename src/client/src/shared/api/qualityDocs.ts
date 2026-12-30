import { useQuery, useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import type { CatalogScope } from './types';

export type QualityDocSource = 'Manual' | 'Fgis' | 'Manufacturer' | 'Web';

export interface QualityDocument {
  id: string;
  documentTypeId: string;
  displayName: string;
  requisites: Record<string, unknown>;
  scanBlobPath?: string | null;
  scanFileName?: string | null;
  scanMimeType?: string | null;
  source: QualityDocSource;
  scope: CatalogScope;
  scopeId?: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface MaterialQualityLink {
  id: string;
  scope: CatalogScope;
  scopeId?: string | null;
  materialKey: string;
  /** Человеческое имя материала на момент привязки (issue #554). Пусто у старых связок. */
  materialLabel?: string | null;
  qualityDocumentId: string;
  qualityDocumentName: string;
  qualityDocumentType?: string | null;
  createdAt: string;
  updatedAt: string;
}

/** Материал для привязки: ключ и, если есть под рукой, человеческое имя. */
export interface MaterialLinkInput {
  key: string;
  label?: string | null;
  materialTypeId?: string | null;
}

export interface QualityMaterial {
  key: string;
  legacyKey: string | null;
  materialTypeId: string | null;
  isMaterialFamily: boolean;
  label: string;
  idValues: string[];
}

export const qualityMaterialsKey = ['quality-materials'] as const;

export async function invalidateQualityMaterials(qc: QueryClient, documentId?: string | null) {
  const queryKey = documentId ? [...qualityMaterialsKey, documentId] : qualityMaterialsKey;
  // Если первое чтение ещё идёт, обычная инвалидация может дождаться старого ответа.
  await qc.cancelQueries({ queryKey });
  return qc.invalidateQueries({ queryKey });
}

export function useQualityMaterials(documentId: string, version: string, enabled: boolean) {
  return useQuery({
    queryKey: [...qualityMaterialsKey, documentId, version],
    queryFn: ({ signal }) => apiClient.get<QualityMaterial[]>(`/quality-docs/materials/${documentId}`, { signal }).then(r => r.data),
    refetchOnMount: 'always',
    enabled,
  });
}

// ─── Library ────────────────────────────────────────────────────────────────

export function useListQualityDocs(params: { scope?: CatalogScope; scopeId?: string; search?: string; enabled?: boolean }) {
  const { scope, scopeId, search, enabled = true } = params;
  return useQuery({
    queryKey: ['quality-docs', scope ?? null, scopeId ?? null, search ?? ''],
    queryFn: () => apiClient.get<QualityDocument[]>('/quality-docs', { params: { scope, scopeId, search } }).then(r => r.data),
    enabled,
  });
}

export function useCreateQualityDoc() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (payload: {
      documentTypeId: string; displayName: string; requisites: Record<string, unknown>;
      scope: CatalogScope; scopeId?: string | null; source?: QualityDocSource;
      scanBlobPath?: string | null; scanFileName?: string | null; scanMimeType?: string | null;
    }) => apiClient.post<QualityDocument>('/quality-docs', payload).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['quality-docs'] }),
  });
}

export function useUpdateQualityDoc() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, documentTypeId, displayName, requisites }: { id: string; documentTypeId: string; displayName: string; requisites: Record<string, unknown> }) =>
      apiClient.put<QualityDocument>(`/quality-docs/${id}`, { documentTypeId, displayName, requisites }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['quality-docs'] }),
  });
}

export function useSetQualityDocScan() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, scanBlobPath, scanFileName, scanMimeType }: { id: string; scanBlobPath?: string | null; scanFileName?: string | null; scanMimeType?: string | null }) =>
      apiClient.put<QualityDocument>(`/quality-docs/${id}/scan`, { scanBlobPath, scanFileName, scanMimeType }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['quality-docs'] }),
  });
}

export function useDeleteQualityDoc() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => apiClient.delete(`/quality-docs/${id}`).then(() => id),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['quality-docs'] });
      qc.invalidateQueries({ queryKey: ['quality-doc-links'] });
    },
  });
}

// ─── Recognition (vision-LLM) ─────────────────────────────────────────────────

export interface RecognitionFieldReq { path: string; title: string; type: string; options?: string[]; }

/** Извлекает реквизиты из загруженного скана (blobPath) по списку плоских полей.
 * promptKind: 'titleblock' — промпт под штамп чертежа/документа по ГОСТ Р 21.101-2020,
 * не задан — общий промпт (сертификат/декларация). */
export async function recognizeDocument(
  req: { blobPath: string; mimeType: string; fields: RecognitionFieldReq[]; silent?: boolean; promptKind?: 'titleblock' },
): Promise<{ values: Record<string, unknown>; pageCount: number | null }> {
  // Значения приходят В ОБЪЯВЛЕННОМ ВИДЕ (issue #1005): число — числом, логическое — логическим,
  // прочее — строкой. Приводит их сервер одним правилом; «строка, и разбирайтесь сами» было
  // прежним контрактом, и по нему в числовое поле ложилась строка.
  const { data } = await apiClient.post<{ values: Record<string, unknown>; pageCount: number | null }>('/quality-docs/recognize', req);
  return { values: data.values ?? {}, pageCount: data.pageCount ?? null };
}

// ─── Web search & import ──────────────────────────────────────────────────────

export interface SearchCandidate { title: string; url: string; snippet: string; source: string; }

/** Подпись источника кандидата (`source` — код ступени поиска на сервере, TieredWebSearch). */
export const SEARCH_SOURCE_LABEL: Record<string, string> = { file: 'Файл', fgis: 'ФГИС', manufacturer: 'Произв.', web: 'Веб' };

export async function searchQualityDocs(query: string): Promise<SearchCandidate[]> {
  const { data } = await apiClient.post<SearchCandidate[]>('/quality-docs/search', { query });
  return data;
}

export async function importQualityDocFromUrl(req: { url: string; title: string; documentTypeId: string; scope: CatalogScope; scopeId?: string | null }): Promise<QualityDocument> {
  const { data } = await apiClient.post<QualityDocument>('/quality-docs/import-url', req);
  return data;
}

// ─── Suggestions ──────────────────────────────────────────────────────────────

export interface LinkSuggestion {
  materialKey: string;
  materialName: string;
  qualityDocumentId: string;
  docDisplayName: string;
  score: number;
}

export async function suggestLinks(req: {
  setId: string;
  materials: { key: string; name: string; materialTypeId?: string | null }[];
}): Promise<LinkSuggestion[]> {
  const { data } = await apiClient.post<LinkSuggestion[]>('/quality-docs/suggest', req);
  return data;
}

// ─── Links ──────────────────────────────────────────────────────────────────

/** Без `scope` — связки ВСЕХ областей (для экрана контроля, issue #554). */
export function useListMaterialLinks(params: { scope?: CatalogScope; scopeId?: string; enabled?: boolean } = {}) {
  const { scope, scopeId, enabled = true } = params;
  return useQuery({
    queryKey: ['quality-doc-links', scope ?? null, scopeId ?? null],
    queryFn: () => apiClient.get<MaterialQualityLink[]>('/quality-docs/links', { params: { scope, scopeId } }).then(r => r.data),
    enabled,
  });
}

export function useSetMaterialLinks() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (payload: { scope: CatalogScope; scopeId?: string | null; materials: MaterialLinkInput[]; qualityDocumentId: string }) =>
      apiClient.post<{ linked: number }>('/quality-docs/links', payload).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['quality-doc-links'] }),
  });
}

/** Пакетный разрыв (issue #556): 69 связок одного документа нельзя снимать 69 запросами. */
export function useRemoveMaterialLinks() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (ids: string[]) =>
      apiClient.post<{ removed: number }>('/quality-docs/links/delete', { ids }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['quality-doc-links'] }),
  });
}

export function useRemoveMaterialLink() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => apiClient.delete(`/quality-docs/links/${id}`).then(() => id),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['quality-doc-links'] }),
  });
}
