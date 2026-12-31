// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeAll, expect, it, vi } from 'vitest';
import { MemoryRouter, Route, Routes } from 'react-router';
import { apiClient } from '@/shared/api/client';
import { qualityMaterialsKey } from '@/shared/api/qualityDocs';
import type { DocumentInstance, DocumentSet, DocumentType } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { DocumentEditorPage } from '../DocumentEditorPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn(), put: vi.fn(), delete: vi.fn() } }));

beforeAll(() => {
  globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;
});
afterEach(() => { cleanup(); vi.resetAllMocks(); });

const documentType = { id: 'act-type', name: 'Акт', kind: 'Document',
  schema: { fields: [{ key: 'Материалы', type: 'array', typeId: 'material' }] } } as unknown as DocumentType;
const materialType = { id: 'material', name: 'Материал', kind: 'Composite', schema: { fields: [] } } as unknown as DocumentType;
const instance: DocumentInstance = {
  id: 'doc', documentSetId: 'set', documentTypeId: documentType.id, name: 'АОСР', requisites: {}, pluginData: {},
  updatedAt: '2026-05-12T10:00:00Z', createdAt: '2026-05-12T10:00:00Z', templateId: null, templateIds: null,
  templateParams: null, generatedFiles: [], sortOrder: 0, status: 'Draft',
};

function renderDocumentEditor(client: QueryClient) {
  return render(<QueryClientProvider client={client}>
    <MemoryRouter initialEntries={['/document-sets/site/sets/set/documents/doc']}><SnackbarProvider>
      <Routes><Route path="/document-sets/:constructionId/sets/:setId/documents/:instanceId" element={<DocumentEditorPage />} /></Routes>
    </SnackbarProvider></MemoryRouter>
  </QueryClientProvider>);
}

it.each([
  { sourceMapping: true, canReadCsv: true, isMaterialFamily: true },
  { sourceMapping: false, canReadCsv: true, isMaterialFamily: true },
  { sourceMapping: false, canReadCsv: false, isMaterialFamily: true },
  { sourceMapping: false, canReadCsv: true, isMaterialFamily: false },
])('открывает качество только для материалов CSV ($sourceMapping, $canReadCsv, $isMaterialFamily)', async ({
  sourceMapping, canReadCsv, isMaterialFamily,
}) => {
  const subtype = { ...materialType, id: 'material-subtype', parentId: materialType.id,
    schema: { fields: [{ key: 'Качество', type: 'complex', tags: ['material.qualityDocLink'] }] } };
  const set: DocumentSet = { id: 'set', name: 'Комплект', sectionId: 'section',
    createdAt: instance.createdAt, updatedAt: instance.updatedAt, instances: [instance] };
  const mapping = { Наименование: 'N', Единица: '@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"}}' };
  const csv = { id: 'binding', ownerId: instance.id, sourceId: 'csv', targetFieldKey: 'Материалы', mapping: sourceMapping ? {} : mapping,
    source: { id: 'csv', name: 'Материалы', file: { format: 'Csv' }, materializeTypeId: sourceMapping ? materialType.id : null,
      materializeMapping: sourceMapping ? mapping : null } };
  const materialRows = ['м', 'шт'].map((unit, i) => ({
    key: `кабель | 72c1e833-e267-4eba-8a02-19059049410${i}`, legacyKey: 'кабель | ',
    label: `Кабель · ${unit}`, idValues: ['Кабель', unit], materialTypeId: materialType.id, isMaterialFamily,
  }));
  const account = { permissions: ['id.document.read', 'core.types.read', ...(canReadCsv ? ['core.datasets.read'] : [])], modules: [] };
  const materialsUrl = '/quality-docs/materials/doc';
  let currentRows = materialRows;
  const materials = vi.fn(async () => ({ data: currentRows }));
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/account/access') return { data: account };
    if (url === '/document-sets/set') return { data: set };
    if (url === '/document-types') return { data: [documentType, materialType, subtype] };
    if (url === '/datasets/bindings') return { data: [csv] };
    if (url === materialsUrl) return materials();
    return { data: [] };
  });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const queryKey = [...qualityMaterialsKey, instance.id, instance.updatedAt];
  renderDocumentEditor(client);
  const quality = { name: 'Документы качества' };
  if (!canReadCsv) {
    await screen.findByRole('tab', { name: 'Генерация' });
    await waitFor(() => expect(client.getQueryData(['datasets', 'bindings', instance.id])).toEqual([csv]));
    expect(screen.queryByRole('tab', quality)).toBeNull();
    expect(materials).not.toHaveBeenCalled();
    return;
  }
  if (!isMaterialFamily) {
    await waitFor(() => expect(client.getQueryData(queryKey)).toEqual(materialRows));
    expect(screen.queryByRole('tab', quality)).toBeNull();
    return;
  }
  fireEvent.click(await screen.findByRole('tab', quality));
  const panel = await screen.findByRole('tabpanel', quality);
  for (const row of materialRows)
    expect(await within(panel).findByRole('checkbox', { name: `Выбрать «${row.label}»` })).toBeDefined();

  await waitFor(() => expect(client.isFetching({ queryKey })).toBe(0));
  fireEvent.click(screen.getByRole('tab', { name: 'Реквизиты' }));
  const readsBeforeReopen = materials.mock.calls.length;
  const oldRow = materialRows[0];
  currentRows = [{ ...oldRow, key: 'кабель | 84b98e3a-6a01-4761-9169-077d58aaf354' }, materialRows[1]];
  fireEvent.click(screen.getByRole('tab', quality));
  await waitFor(() => expect(materials).toHaveBeenCalledTimes(readsBeforeReopen + 1));
  await waitFor(() => expect(client.getQueryData(queryKey)).toEqual(currentRows));
});

it('отклоняет открытую подсказку после смены версии при совпадении ключа и счётчиков', async () => {
  const taggedType = { ...materialType, schema: { fields: [{ key: 'Качество', type: 'complex', tags: ['material.qualityDocLink'] }] } };
  const row = { key: 'кабель | 72c1e833-e267-4eba-8a02-19059049410a', label: 'Кабель', idValues: ['Кабель'], materialTypeId: 'article' };
  const nextInstance = { ...instance, updatedAt: '2026-05-12T10:01:00Z' };
  const nextRow = { ...row, materialTypeId: 'batch' };
  let saved = instance;
  let rows = [row];
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/account/access') return { data: { permissions: ['id.document.read', 'id.quality.edit', 'core.types.read'], modules: [] } };
    if (url === '/document-sets/set') return { data: { id: 'set', name: 'Комплект', sectionId: 'section', instances: [saved] } };
    if (url === '/document-types') return { data: [documentType, taggedType] };
    if (url === '/quality-docs/materials/doc') return { data: rows };
    return { data: [] };
  });
  const suggestion = { materialKey: row.key, materialName: row.label, docDisplayName: 'Сертификат', score: 1 };
  vi.mocked(apiClient.post)
    .mockResolvedValueOnce({ data: [{ ...suggestion, qualityDocumentId: 'previous-cert' }] })
    .mockResolvedValueOnce({ data: [{ ...suggestion, qualityDocumentId: 'current-cert' }] })
    .mockResolvedValueOnce({ data: { linked: 1 } });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  renderDocumentEditor(client);
  fireEvent.click(await screen.findByRole('tab', { name: 'Документы качества' }));
  await screen.findByText(row.label);
  const suggest = { name: 'Предложить по истории' };
  const apply = { name: 'Применить выбранные (1)' };
  fireEvent.click(screen.getByRole('button', suggest));
  await screen.findByRole('button', apply);
  expect(client.getQueryState([...qualityMaterialsKey, instance.id, instance.updatedAt])?.dataUpdateCount).toBe(1);

  saved = nextInstance;
  rows = [nextRow];
  await act(() => client.refetchQueries({ queryKey: ['document-sets', 'set'], exact: true }));
  const nextKey = [...qualityMaterialsKey, instance.id, nextInstance.updatedAt];
  await waitFor(() => expect(client.getQueryData(nextKey)).toEqual([nextRow]));
  expect(client.getQueryState(nextKey)?.dataUpdateCount).toBe(1);

  fireEvent.click(screen.getByRole('button', apply));
  expect(await screen.findByText(/Повторите подбор по истории/)).toBeDefined();
  expect(apiClient.post).toHaveBeenCalledTimes(1);
  expect(screen.queryByRole('button', apply)).toBeNull();

  fireEvent.click(screen.getByRole('button', suggest));
  fireEvent.click(await screen.findByRole('button', apply));
  await waitFor(() => expect(apiClient.post).toHaveBeenNthCalledWith(3, '/quality-docs/links', {
    scope: 'Set', scopeId: 'set', qualityDocumentId: 'current-cert',
    materials: [{ key: nextRow.key, label: nextRow.label, materialTypeId: nextRow.materialTypeId }],
  }));
});
