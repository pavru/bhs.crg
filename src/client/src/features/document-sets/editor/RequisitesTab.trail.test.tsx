// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { PropsWithChildren } from 'react';
import { MemoryRouter, Route, Routes } from 'react-router';
import { ACCESS_KEY } from '@/shared/api/access';
import { apiClient } from '@/shared/api/client';
import { resolutionDiagnosticsKey, useResolutionDiagnostics, type ResolutionDiagnostic } from '@/shared/api/documentSets';
import { useDeleteDataSetFile, useListDataSetBindings, useUpdateDataSetFile } from '@/shared/api/datasets';
import type { SchemaField } from '@/shared/api/schema';
import type { DocumentInstance, DocumentSet, DocumentType } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { RequisitesTab, type SaveRef } from './RequisitesTab';
import { invalidSourceDiagnosticsByField } from './brokenRefs';
import { DocumentEditorPage } from '../DocumentEditorPage';

/**
 * Хвост поля реквизита из источника и под замком (D7 sharedui-md3-19, [UI-86]) — на самой вкладке, а не на
 * её кусках: что кнопка привязки ушла из угла ячейки в хвост, решает условие формы, и проверить его можно
 * только целой вкладкой (ревью PR #1775). Адреса подменены: привязка документа отвечает одним источником,
 * распознанным со скана, остальные чтения — пусто.
 */

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn(), put: vi.fn(), delete: vi.fn() } }));

beforeAll(() => {
  globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;
});
afterEach(() => { cleanup(); vi.resetAllMocks(); });

const fields: SchemaField[] = [
  { key: 'Дата', title: 'Дата начала работ', type: 'date', required: true, locked: true },
  { key: 'Количество', title: 'Количество экземпляров', type: 'number', required: true, locked: true },
  { key: 'Примечание', title: 'Примечание', type: 'string', required: true },
  { key: 'Номер', title: 'Номер', type: 'string', required: false },
] as SchemaField[];

const binding = { id: 'b1', ownerId: 'doc', sourceId: 's1', targetFieldKey: null as string | null,
  mapping: { Количество: 'Количество', Примечание: 'Наименование' } as Record<string, string>,
  source: { id: 's1', name: 'Шапка счёта', origin: 'Recognized', recognitionStale: false, staleReason: null } };

const damagedSource = { $ref: 'document', instanceId: 'old', fieldKey: 'Источник', displayName: 'Повреждённый источник' };
const healthySource = { ...damagedSource, instanceId: 'healthy', displayName: 'Исправный источник' };
const sourceError = 'В документе-источнике (id old) некорректный формат реквизитов.';
const sourceField = { key: 'Источник', title: 'Источник', type: 'complex', typeId: 'material' } as SchemaField;
const sourceType = { id: 'source-type', name: 'Акт', kind: 'Document', schema: { fields: [sourceField] } } as unknown as DocumentType;
const materialType = { id: 'material', name: 'Материал', kind: 'Composite', schema: { fields: [] } } as unknown as DocumentType;
const profileType = { ...materialType, id: 'construction-profile', schema: { tags: ['profile.construction'], fields: [] } };
const generationAccess = { permissions: ['id.document.read', 'id.document.generate', 'core.types.read', 'core.datasets.read'], modules: [] };
const originalDocument: DocumentInstance = { id: 'doc', documentSetId: 'set', documentTypeId: sourceType.id, name: 'АОСР',
  requisites: { Источник: damagedSource }, pluginData: {}, updatedAt: '2026-05-12T10:00:00Z', createdAt: '2026-05-12T10:00:00Z',
  templateId: null, templateIds: null, templateParams: null, generatedFiles: [], sortOrder: 0, status: 'Draft' };
const replacement: DocumentInstance = { ...originalDocument, id: healthySource.instanceId, name: healthySource.displayName,
  requisites: { Источник: { Наименование: 'Муфта' } } };
const savedDocument: DocumentInstance = { ...originalDocument, requisites: { Источник: healthySource },
  updatedAt: '2026-05-12T10:01:00Z' };

function renderDocumentEditor(client: QueryClient) {
  return render(<QueryClientProvider client={client}>
    <MemoryRouter initialEntries={['/document-sets/site/sets/set/documents/doc']}><SnackbarProvider>
      <Routes><Route path="/document-sets/:constructionId/sets/:setId/documents/:instanceId" element={<DocumentEditorPage />} /></Routes>
    </SnackbarProvider></MemoryRouter>
  </QueryClientProvider>);
}

function renderTab(canEdit = true, diagnostic?: ResolutionDiagnostic, rows?: typeof damagedSource[],
  loadDiagnostics = async () => ({ data: diagnostic ? [diagnostic] : [] }), pluginData = {}, bindings = [binding],
  fieldKey = sourceField.key, storedRequisites?: DocumentInstance['requisites']) {
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/account/access') {
      const permissions = canEdit ? [...generationAccess.permissions, 'core.datasets.edit'] : generationAccess.permissions;
      return { data: { ...generationAccess, permissions } };
    }
    if (url === '/generate/validate/doc') return loadDiagnostics();
    return { data: url === '/datasets/bindings' ? bindings : [] };
  });
  vi.mocked(apiClient.post).mockImplementation(() => Promise.resolve({ data: [] }));
  const requisites = storedRequisites ?? (diagnostic ? { [fieldKey]: rows ?? damagedSource } : { Дата: '2026-05-12' });
  const schemaFields = diagnostic ? [{ ...sourceField, key: fieldKey, type: rows ? 'array' : 'complex' } as SchemaField] : fields;
  const instance = { ...originalDocument, requisites, pluginData };
  const saveRef: SaveRef = { current: null };
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const tree = (saved: DocumentInstance) =>
    <QueryClientProvider client={client}>
      <MemoryRouter><SnackbarProvider>
        <RequisitesTab instance={saved} setId="set" schemaFields={schemaFields} allDocTypes={[sourceType, materialType]}
          docType={undefined} otherInstances={[replacement]} onClose={() => {}} onDirty={() => {}}
          saveRef={saveRef} onBaseState={() => {}} baseControlRef={{ current: null }} />
      </SnackbarProvider></MemoryRouter>
    </QueryClientProvider>;
  const view = render(tree(instance));
  return { saveRef, showSavedReplacement: () => view.rerender(tree(savedDocument)) };
}

/** Ячейка поля по его подписи в вырезе. */
const cellOf = (name: string) => screen.getByLabelText(name).closest('.col-span-1') as HTMLElement;

it('показывает ошибку реквизитов существующего источника и убирает её при снятии ссылки', async () => {
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path: 'Источник', message: sourceError });

  expect(await screen.findByText(sourceError)).toBeDefined();
  expect(screen.queryByText(/целевой объект не найден или удалён/u)).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Снять ссылку' }));
  expect(screen.queryByText(sourceError)).toBeNull();
});

it('убирает ошибку прежнего источника сразу после замены ссылки', async () => {
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path: 'Источник', message: sourceError });

  expect(await screen.findByText(sourceError)).toBeDefined();
  fireEvent.click(screen.getByRole('button', { name: damagedSource.displayName }));
  fireEvent.click(await screen.findByRole('option', { name: /Исправный источник/u }));

  expect(screen.getByRole('button', { name: /Исправный источник/u })).toBeDefined();
  expect(screen.queryByText(sourceError)).toBeNull();
});

it('убирает ошибку ручного K при отдельном ключе плагина K', async () => {
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path: 'K', message: sourceError,
    field: { key: 'K', isExternal: false } }, undefined, undefined, { 'K': 'Данные плагина' }, undefined, 'K');

  await screen.findByText(sourceError);
  fireEvent.click(screen.getByRole('button', { name: damagedSource.displayName }));
  fireEvent.click(await screen.findByRole('option', { name: /Исправный источник/u }));
  expect(screen.getByRole('button', { name: /Исправный источник/u })).toBeDefined();
  expect(screen.queryByText(sourceError)).toBeNull();
});

it('показывает ошибку собственного K при диагностике по пути k, полученному из базы', async () => {
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path: 'k', message: sourceError,
    field: { key: 'K', isExternal: false, requisitePath: 'K' } }, undefined, undefined, undefined, undefined, 'K');

  expect(await screen.findByText(sourceError)).toBeDefined();
  fireEvent.click(screen.getByRole('button', { name: damagedSource.displayName }));
  fireEvent.click(await screen.findByRole('option', { name: /Исправный источник/u }));
  expect(screen.queryByText(sourceError)).toBeNull();
});

it('оставляет ошибку действующего k при замене исправной ссылки в другом написании K', async () => {
  const previousHealthy = { ...healthySource, instanceId: 'previous-healthy', displayName: 'Прежняя исправная ссылка' };
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path: 'K', message: sourceError,
    field: { key: 'K', isExternal: false, requisitePath: 'k' } }, undefined, undefined, undefined, undefined, 'K',
    { K: previousHealthy, k: damagedSource });

  expect(await screen.findByText(`k — ${sourceError}`)).toBeDefined();
  fireEvent.click(screen.getByRole('button', { name: previousHealthy.displayName }));
  fireEvent.click(await screen.findByRole('option', { name: /Исправный источник/u }));
  expect(screen.getByRole('button', { name: /Исправный источник/u })).toBeDefined();
  expect(screen.getByText(`k — ${sourceError}`)).toBeDefined();
});

it('оставляет ошибку профиля уровня при правке одноимённого ручного реквизита', async () => {
  const path = 'Уровень.стройка.Ссылка';
  const manualSource = { ...healthySource, instanceId: 'manual', displayName: 'Ручная ссылка' };
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path, message: sourceError,
    field: { key: 'Уровень', isExternal: true } }, undefined, undefined, undefined, undefined, 'Уровень',
    { Уровень: manualSource });

  const note = `${path} — ${sourceError}`;
  await screen.findByText(note);
  fireEvent.click(screen.getByRole('button', { name: manualSource.displayName }));
  fireEvent.click(await screen.findByRole('option', { name: /Исправный источник/u }));

  expect(screen.getByRole('button', { name: /Исправный источник/u })).toBeDefined();
  expect(screen.getByText(note)).toBeDefined();
});

it('убирает ошибку удалённой строки массива при оставшейся исправной ссылке', async () => {
  const path = 'Источник[0]';
  const note = `${path} — ${sourceError}`;
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path, message: sourceError }, [damagedSource, healthySource]);

  expect(await screen.findByText(note)).toBeDefined();
  fireEvent.click(screen.getByRole('button', { name: /Источник.*2 стр/u }));
  fireEvent.click(screen.getByRole('button', { name: 'Удалить строку 1' }));

  expect(screen.getByText(healthySource.displayName)).toBeDefined();
  expect(screen.queryByText(note)).toBeNull();
});

it.each([
  { scenario: 'без привязки массива', bindings: [binding] },
  { scenario: 'с устаревшей привязкой к ключу другого регистра', bindings: [{ ...binding, targetFieldKey: 'источник' }] },
])('сдвигает ошибку повреждённой ссылки после удаления соседней строки ($scenario)', async ({ bindings }) => {
  const path = 'Источник[1]';
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path, message: sourceError },
    [healthySource, damagedSource], undefined, undefined, bindings);

  expect(await screen.findByText(`${path} — ${sourceError}`)).toBeDefined();
  fireEvent.click(screen.getByRole('button', { name: /Источник.*2 стр/u }));
  fireEvent.click(screen.getByRole('button', { name: 'Удалить строку 1' }));

  expect(screen.getByText(damagedSource.displayName)).toBeDefined();
  expect(screen.getByText(`Источник[0] — ${sourceError}`)).toBeDefined();
  expect(screen.queryByText(`${path} — ${sourceError}`)).toBeNull();
});

it('оставляет ошибку CSV у поля, которое заполняет материализация при пустом собственном маппинге', async () => {
  const path = 'Источник.Ссылка';
  const materialized = { ...binding, mapping: { Номер: '' },
    source: { ...binding.source, materializeTypeId: 'material', materializeMapping: { Источник: '@@ref:Карточка' } } };
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path, message: sourceError,
    field: { key: 'Источник', isExternal: true } },
    undefined, undefined, undefined, [materialized]);

  fireEvent.click(await screen.findByRole('button', { name: /Заполняются автоматически/u }));
  expect(await screen.findByText(`${path} — ${sourceError}`)).toBeDefined();
  expect(screen.queryByRole('button', { name: damagedSource.displayName })).toBeNull();
});

it('сохраняет вложенный путь раскрытия при сдвиге и не дублирует ошибку одинаковых ссылок', () => {
  const row = { Карточка: damagedSource };
  const saved = { Строки: [row, row] };
  const edited = { Строки: [row, { ДругаяКарточка: damagedSource }] };
  const errors: ResolutionDiagnostic[] = [0, 1].map(index => ({
    path: `Строки[${index}].Карточка.Материалы[2].Ссылка`,
    message: sourceError, code: 'invalid-source-data', severity: 'error',
  }));

  expect(invalidSourceDiagnosticsByField(errors, saved, edited).get('Строки')).toEqual([errors[0]]);
});

it('печатает только серверный путь ошибки массива из данных плагина', async () => {
  const path = 'Источник[0]';
  renderTab(true, { severity: 'error', code: 'invalid-source-data', path, message: sourceError,
    field: { key: 'Источник', isExternal: true } },
    [damagedSource, damagedSource], undefined, { источник: [damagedSource, healthySource] });

  expect(await screen.findByText(`${path} — ${sourceError}`)).toBeDefined();
  expect(screen.queryByText(`Источник[1] — ${sourceError}`)).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /Источник.*2 стр/u }));
  fireEvent.click(screen.getByRole('button', { name: 'Удалить строку 1' }));
  fireEvent.click(screen.getByRole('button', { name: 'Удалить строку 1' }));
  expect(screen.getByText(`${path} — ${sourceError}`)).toBeDefined();
});

it.each([false, true])('заново проверяет ручную ссылку после снятия CSV-привязки (прежний запрос в работе: %s)', async pending => {
  const diagnostic = { severity: 'error', code: 'invalid-source-data', path: 'Источник[0]', message: sourceError,
    field: { key: 'Источник', isExternal: true } } as const;
  const previousResult = { data: [diagnostic] };
  let finishPrevious!: (response: typeof previousResult) => void;
  const previous = new Promise<typeof previousResult>(resolve => { finishPrevious = resolve; });
  const validate = vi.fn().mockImplementationOnce(() => pending ? previous : Promise.resolve(previousResult)).mockResolvedValue({ data: [] });
  renderTab(true, diagnostic, [healthySource], validate, undefined, [{ ...binding, targetFieldKey: 'Источник' }]);
  let linked = true;
  vi.mocked(apiClient.delete).mockImplementation(async () => { linked = false; return { data: undefined }; });
  const get = vi.mocked(apiClient.get).getMockImplementation()!;
  vi.mocked(apiClient.get).mockImplementation((url, config) =>
    !linked && url === '/datasets/bindings' ? Promise.resolve({ data: [] }) : get(url, config));

  fireEvent.click(await screen.findByRole('button', { name: /Заполняются автоматически/u }));
  const note = `Источник[0] — ${sourceError}`;
  await waitFor(() => expect(validate).toHaveBeenCalledTimes(1));
  if (!pending) await screen.findByText(note);
  fireEvent.click(screen.getByRole('button', { name: 'Привязка к источнику' }));
  fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Отвязать' }));
  await waitFor(() => expect(apiClient.delete).toHaveBeenCalledWith('/datasets/bindings/b1'));
  fireEvent.click(await screen.findByRole('button', { name: /Источник.*1 стр/u }));
  expect(screen.getByText(healthySource.displayName)).toBeDefined();
  expect(screen.queryByText(note)).toBeNull();
  await waitFor(() => expect(validate).toHaveBeenCalledTimes(2));
  await act(async () => { finishPrevious(previousResult); });
  expect(screen.queryByText(note)).toBeNull();
});

it('при возврате в документ перечитывает диагностику после удаления CSV', async () => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const bindingKey = ['datasets', 'bindings', originalDocument.id];
  const originalBindings = [{ ...binding, targetFieldKey: 'Источник' }];
  client.setQueryData(bindingKey, originalBindings);
  client.setQueryData([...resolutionDiagnosticsKey(originalDocument.id), originalDocument.updatedAt], [
    { severity: 'error', code: 'invalid-source-data', path: 'Источник[0]', message: sourceError,
      field: { key: 'Источник', isExternal: true } },
  ]);
  vi.mocked(apiClient.delete).mockResolvedValue({ data: undefined });
  vi.mocked(apiClient.get).mockImplementation(async url => ({ data: url === '/account/access' ? generationAccess : [] }));

  const { result: file } = renderHook(() => useDeleteDataSetFile(), { wrapper });
  await act(async () => { await file.current.mutateAsync({ id: 'csv', scope: 'System' }); });

  const { result: diagnostics } = renderHook(() => useResolutionDiagnostics(originalDocument, true), { wrapper });
  await waitFor(() => expect(diagnostics.current.data).toEqual([]));
  expect(apiClient.get).toHaveBeenCalledWith('/generate/validate/doc', expect.anything());
  expect(client.getQueryData(bindingKey)).toEqual(originalBindings);
  const { result: bindings } = renderHook(() => useListDataSetBindings({ ownerId: originalDocument.id }), { wrapper });
  await waitFor(() => expect(bindings.current.isFetching).toBe(false));
  expect(bindings.current.data).toEqual([]);
  expect(apiClient.get).toHaveBeenCalledWith('/datasets/bindings', expect.anything());
});

it('после замены CSV проверяет новую ссылку из привязки при пустых реквизитах и данных плагина', async () => {
  const instance = { ...originalDocument, requisites: { Источник: [] } };
  const type = { ...sourceType, schema: { fields: [{ ...sourceField, type: 'doc-array' }] } };
  const set: DocumentSet = { id: 'set', name: 'Комплект', sectionId: 'section',
    createdAt: instance.createdAt, updatedAt: instance.updatedAt, instances: [instance] };
  const external = { severity: 'error', code: 'invalid-source-data', path: 'Источник[0].Карточка',
    field: { key: 'Источник', isExternal: true } } as const;
  const oldMessage = 'Ошибка в ссылке из прежнего CSV.';
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  client.setQueryData([...resolutionDiagnosticsKey(instance.id), instance.updatedAt], [{ ...external, message: oldMessage }]);
  vi.mocked(apiClient.put).mockResolvedValue({ data: { id: 'csv' } });
  const { result: file } = renderHook(() => useUpdateDataSetFile(), { wrapper });
  await act(async () => {
    await file.current.mutateAsync({ id: 'csv', scope: 'System', file: new File(['Ид\nДокумент'], 'data.csv') });
  });
  expect(apiClient.put).toHaveBeenCalledWith('/datasets/files/csv', expect.any(FormData));

  const validate = vi.fn().mockResolvedValue({ data: [{ ...external, message: sourceError }] });
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/document-sets/set') return { data: set };
    if (url === '/document-types') return { data: [type, materialType] };
    if (url === '/datasets/bindings') return { data: [{ ...binding, targetFieldKey: 'Источник' }] };
    if (url === '/generate/validate/doc') return validate();
    if (url === '/account/access') return { data: generationAccess };
    return { data: [] };
  });
  renderDocumentEditor(client);
  fireEvent.click(await screen.findByRole('button', { name: /Заполняются автоматически/u }));
  await screen.findByText(`${external.path} — ${sourceError}`);
  expect(screen.queryByText(`${external.path} — ${oldMessage}`)).toBeNull();

  fireEvent.click(screen.getByRole('tab', { name: 'Генерация' }));
  const generation = await screen.findByRole('tabpanel', { name: 'Генерация' });
  expect(within(generation).getByText(sourceError)).toBeDefined();
  expect(validate).toHaveBeenCalledTimes(1);
});

it.each([
  { source: 'CSV', canGenerate: false },
  { source: 'профиль уровня', canGenerate: false },
  { source: 'список привязок недоступен', canGenerate: false },
  { source: 'список привязок недоступен', canGenerate: true },
])('фоновая диагностика учитывает право генерации ($source, право есть: $canGenerate)', async ({ source, canGenerate }) => {
  const instance = { ...originalDocument, requisites: {} };
  const set: DocumentSet = { id: 'set', name: 'Комплект', sectionId: 'section',
    createdAt: instance.createdAt, updatedAt: instance.updatedAt, instances: [instance] };
  const bindingsDenied = source === 'список привязок недоступен';
  const permissions = ['id.document.read', 'core.types.read', ...(!bindingsDenied ? ['core.datasets.read'] : []),
    ...(canGenerate ? ['id.document.generate'] : [])];
  const access = { permissions, modules: [] };
  const forbidden = { response: { status: 403 } };
  const validate = vi.fn().mockImplementation(async () => {
    if (!canGenerate) throw forbidden;
    return { data: [] };
  });
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/account/access') return { data: access };
    if (url === '/document-sets/set') return { data: set };
    if (url === '/document-types') return { data: source === 'профиль уровня' ? [sourceType, profileType] : [sourceType] };
    if (url === '/datasets/bindings') {
      if (bindingsDenied) throw forbidden;
      return { data: source === 'CSV' ? [{ ...binding, targetFieldKey: 'Источник' }] : [] };
    }
    if (url === '/generate/validate/doc') return validate();
    return { data: [] };
  });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  renderDocumentEditor(client);
  const tab = await screen.findByRole('tab', { name: 'Генерация' });
  await waitFor(() => expect(client.getQueryState(['datasets', 'bindings', instance.id])?.status)
    .toBe(bindingsDenied ? 'error' : 'success'));
  fireEvent.click(tab);
  await screen.findByRole('tabpanel', { name: 'Генерация' });
  await waitFor(() => expect(client.getQueryData(ACCESS_KEY)).toEqual(access));
  if (canGenerate) await waitFor(() => expect(validate).toHaveBeenCalledTimes(1));
  else expect(validate).not.toHaveBeenCalled();
});

it.each([
  { sourceMapping: true, canReadCsv: true, isMaterialFamily: true },
  { sourceMapping: false, canReadCsv: true, isMaterialFamily: true },
  { sourceMapping: false, canReadCsv: false, isMaterialFamily: true },
  { sourceMapping: false, canReadCsv: true, isMaterialFamily: false },
])('открывает качество только для материалов CSV ($sourceMapping, $canReadCsv, $isMaterialFamily)', async ({
  sourceMapping, canReadCsv, isMaterialFamily,
}) => {
  const docType = { ...sourceType, schema: { fields: [{ key: 'Материалы', type: 'array', typeId: materialType.id }] } };
  const subtype = { ...materialType, id: 'material-subtype', parentId: materialType.id,
    schema: { fields: [{ key: 'Качество', type: 'complex', tags: ['material.qualityDocLink'] }] } };
  const instance = { ...originalDocument, requisites: {} };
  const set: DocumentSet = { id: 'set', name: 'Комплект', sectionId: 'section',
    createdAt: instance.createdAt, updatedAt: instance.updatedAt, instances: [instance] };
  const mapping = { Наименование: 'N', Единица: '@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"}}' };
  const csv = { ...binding, targetFieldKey: 'Материалы', mapping: sourceMapping ? {} : mapping,
    source: { ...binding.source, file: { format: 'Csv' }, materializeTypeId: sourceMapping ? materialType.id : null,
      materializeMapping: sourceMapping ? mapping : null } };
  const materialRows = ['м', 'шт'].map((unit, i) => ({
    key: `кабель | 72c1e833-e267-4eba-8a02-19059049410${i}`, legacyKey: 'кабель | ',
    label: `Кабель · ${unit}`, idValues: ['Кабель', unit], materialTypeId: materialType.id, isMaterialFamily,
  }));
  const account = { permissions: ['id.document.read', 'core.types.read', ...(canReadCsv ? ['core.datasets.read'] : [])], modules: [] };
  const materialsUrl = '/quality-docs/materials/doc';
  const materials = vi.fn().mockResolvedValue({ data: materialRows });
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/account/access') return { data: account };
    if (url === '/document-sets/set') return { data: set };
    if (url === '/document-types') return { data: [docType, materialType, subtype] };
    if (url === '/datasets/bindings') return { data: [csv] };
    if (url === materialsUrl) return materials();
    return { data: [] };
  });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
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
    await waitFor(() => expect(client.getQueryData(['quality-materials', instance.id, instance.updatedAt])).toEqual(materialRows));
    expect(screen.queryByRole('tab', quality)).toBeNull();
    return;
  }
  fireEvent.click(await screen.findByRole('tab', quality));
  const panel = await screen.findByRole('tabpanel', quality);
  for (const row of materialRows)
    expect(await within(panel).findByRole('checkbox', { name: `Выбрать «${row.label}»` })).toBeDefined();
});

it.each([false, true])('игнорирует запоздалый GET привязок после удаления файла (редактор открыт: %s)', async keepOpen => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const owner = { ownerId: originalDocument.id };
  let finishOld!: (response: { data: (typeof binding)[] }) => void;
  const old = new Promise<{ data: (typeof binding)[] }>(resolve => { finishOld = resolve; });
  vi.mocked(apiClient.get).mockReturnValueOnce(old).mockResolvedValue({ data: [] });
  vi.mocked(apiClient.delete).mockResolvedValue({ data: undefined });

  const before = renderHook(() => useListDataSetBindings(owner), { wrapper });
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledTimes(1));
  const oldSignal = vi.mocked(apiClient.get).mock.calls[0][1]?.signal;
  if (!keepOpen) before.unmount();
  const { result: file } = renderHook(() => useDeleteDataSetFile(), { wrapper });
  await act(async () => { await file.current.mutateAsync({ id: 'csv', scope: 'System' }); });
  expect(apiClient.delete).toHaveBeenCalledWith('/datasets/files/csv');
  expect(oldSignal?.aborted).toBe(true);
  await act(async () => { finishOld({ data: [binding] }); });

  const { result } = keepOpen ? before : renderHook(() => useListDataSetBindings(owner), { wrapper });
  await waitFor(() => expect(result.current.data).toEqual([]));
  expect(apiClient.get).toHaveBeenCalledTimes(2);
});

it('сопоставляет по одному пути на каждую оставшуюся строку с повторяющейся ссылкой', () => {
  const rows = Array.from({ length: 5000 }, () => ({ Карточка: { ...damagedSource } }));
  const diagnostics: ResolutionDiagnostic[] = rows.map((_, index) => ({
    path: `Строки[${index}].Карточка.Материалы[2].Ссылка`,
    message: sourceError, code: 'invalid-source-data', severity: 'error',
  }));

  const notes = invalidSourceDiagnosticsByField(diagnostics, { Строки: rows }, { Строки: rows.slice(1) }).get('Строки');

  expect(notes).toEqual(diagnostics.slice(0, -1));
});

it('игнорирует запоздалую диагностику прежнего источника после сохранения замены', async () => {
  const diagnostic = { severity: 'error', code: 'invalid-source-data', path: 'Источник', message: sourceError } as const;
  let finishPrevious!: (response: { data: ResolutionDiagnostic[] }) => void;
  const previous = new Promise<{ data: ResolutionDiagnostic[] }>(resolve => { finishPrevious = resolve; });
  const validate = vi.fn().mockReturnValueOnce(previous).mockResolvedValue({ data: [] });
  const { saveRef, showSavedReplacement } = renderTab(true, diagnostic, undefined, validate);
  vi.mocked(apiClient.put).mockResolvedValue({ data: savedDocument });

  await waitFor(() => expect(validate).toHaveBeenCalledTimes(1));
  fireEvent.click(screen.getByRole('button', { name: damagedSource.displayName }));
  fireEvent.click(await screen.findByRole('option', { name: /Исправный источник/u }));
  await act(async () => { expect(await saveRef.current!()).toBe(true); });
  expect(apiClient.put).toHaveBeenCalledWith('/document-sets/set/documents/doc/requisites',
    { Источник: expect.objectContaining({ instanceId: healthySource.instanceId }) });
  showSavedReplacement();

  await waitFor(() => expect(validate).toHaveBeenCalledTimes(2));
  await act(async () => { finishPrevious({ data: [diagnostic] }); });
  expect(screen.getByRole('button', { name: /Исправный источник/u })).toBeDefined();
  expect(screen.queryByText(sourceError)).toBeNull();
});

it('после снятия и сохранения последней ручной ссылки проверяет действующий профиль уровня', async () => {
  const path = 'Уровень.стройка.Ссылка';
  const diagnostic = { severity: 'error', code: 'invalid-source-data', path, message: sourceError,
    field: { key: 'Уровень', isExternal: true } } as const;
  const instance = { ...originalDocument, requisites: { Уровень: {
    $ref: 'instance', instanceId: healthySource.instanceId, displayName: healthySource.displayName,
  } } };
  const saved = { ...instance, requisites: { Уровень: null }, updatedAt: savedDocument.updatedAt };
  const type = { ...sourceType, schema: { fields: [{ ...sourceField, key: 'Уровень', type: 'doc-ref', typeId: sourceType.id }] } };
  const set: DocumentSet = { id: 'set', name: 'Комплект', sectionId: 'section',
    createdAt: instance.createdAt, updatedAt: instance.updatedAt, instances: [instance] };
  const validate = vi.fn().mockResolvedValue({ data: [diagnostic] });
  const readSet = vi.fn().mockResolvedValueOnce({ data: set }).mockResolvedValue({ data: { ...set, instances: [saved] } });
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/document-sets/set') return readSet();
    if (url === '/document-sets/set/available-instances') return { data: [replacement] };
    if (url === '/document-types') return { data: [type, materialType, profileType] };
    if (url === '/generate/validate/doc') return validate();
    if (url === '/account/access') return { data: generationAccess };
    return { data: [] };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: saved });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  renderDocumentEditor(client);

  const note = `${path} — ${sourceError}`;
  await screen.findByText(note);
  fireEvent.click(screen.getByRole('button', { name: 'Снять ссылку' }));
  expect(screen.getByText(note)).toBeDefined();
  fireEvent.click(screen.getByRole('tab', { name: 'Генерация' }));
  fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Сохранить' }));
  const generation = await screen.findByRole('tabpanel', { name: 'Генерация' });
  expect(apiClient.put).toHaveBeenCalledWith('/document-sets/set/documents/doc/requisites', { Уровень: null });
  await within(generation).findByText(sourceError);
  expect(validate).toHaveBeenCalledTimes(2);

  fireEvent.click(screen.getByRole('tab', { name: 'Реквизиты' }));
  expect(await screen.findByText(note)).toBeDefined();
  expect(screen.queryByRole('button', { name: 'Снять ссылку' })).toBeNull();
  expect(validate).toHaveBeenCalledTimes(2);
});

it.each(['успех', 'ошибка'])('при переходе в «Генерацию» использует сохранённую ссылку до перечитывания комплекта (%s)', async refresh => {
  const diagnostic = { severity: 'error', code: 'invalid-source-data', path: 'Источник', message: sourceError };
  const documentSet: DocumentSet = { id: 'set', name: 'Комплект', sectionId: 'section',
    createdAt: originalDocument.createdAt, updatedAt: originalDocument.updatedAt, instances: [originalDocument] };
  let finishRefresh!: () => void;
  const pendingRefresh = new Promise((resolve, reject) => {
    finishRefresh = () => {
      if (refresh === 'ошибка') reject(new Error('Комплект временно недоступен'));
      else resolve({ data: { ...documentSet, instances: [{ ...savedDocument, updatedAt: '2026-05-12T10:01:00.12345Z' }] } });
    };
  });
  const readSet = vi.fn().mockResolvedValueOnce({ data: documentSet }).mockReturnValue(pendingRefresh);
  const validate = vi.fn().mockResolvedValueOnce({ data: [diagnostic] }).mockResolvedValue({ data: [] });
  vi.mocked(apiClient.get).mockImplementation(async url => {
    if (url === '/document-sets/set') return readSet();
    if (url === '/document-sets/set/available-instances') return { data: [replacement] };
    if (url === '/document-types') return { data: [sourceType, materialType] };
    if (url === '/generate/validate/doc') return validate();
    if (url === '/account/access') return { data: generationAccess };
    return { data: [] };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: { ...savedDocument, updatedAt: '2026-05-12T10:01:00.1234507Z' } });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  renderDocumentEditor(client);

  let showedOldError = false;
  const watcher = new MutationObserver(() => {
    const panel = screen.queryByRole('tabpanel', { name: 'Генерация' });
    showedOldError ||= panel?.textContent?.includes(sourceError) ?? false;
  });
  try {
    await screen.findByText(sourceError);
    watcher.observe(document.body, { subtree: true, childList: true, characterData: true });
    fireEvent.click(screen.getByRole('button', { name: damagedSource.displayName }));
    fireEvent.click(await screen.findByRole('option', { name: /Исправный источник/u }));
    fireEvent.click(screen.getByRole('tab', { name: 'Генерация' }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Сохранить' }));

    const generation = await screen.findByRole('tabpanel', { name: 'Генерация' });
    expect(readSet).toHaveBeenCalledTimes(2);
    await waitFor(() => expect(validate).toHaveBeenCalledTimes(2));
    expect(within(generation).queryByText(sourceError)).toBeNull();
  } finally {
    await act(async () => { finishRefresh(); });
    watcher.disconnect();
  }
  await waitFor(() => expect(client.isFetching({ queryKey: ['document-sets', 'set'] })).toBe(0));
  expect(validate).toHaveBeenCalledTimes(2);
  expect(screen.queryByText(sourceError)).toBeNull();
  expect(showedOldError).toBe(false);
});

describe('RequisitesTab: хвост поля из источника и под замком', () => {
  it('у привязанного — одна кнопка в хвосте, у запертого с привязкой — замок и кнопка, у запертого — замок', async () => {
    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /Заполняются автоматически/ }));
    await screen.findByRole('button', { name: 'Снять привязку к источнику' });

    const bound = cellOf('Примечание');
    expect(within(bound).getAllByRole('button').map(b => b.getAttribute('aria-label'))).toEqual(['Привязка к источнику']);
    const both = cellOf('Количество экземпляров');
    expect(within(both).getAllByRole('button').map(b => b.getAttribute('aria-label'))).toEqual(['Снять привязку к источнику']);
    const lockOnly = cellOf('Дата начала работ');
    expect(within(lockOnly).queryAllByRole('button')).toEqual([]);

    // Кнопка — в слоте хвоста поля, а не в углу ячейки: в углу она накрыла бы хвост.
    for (const cell of [bound, both]) expect(within(cell).getByRole('button').closest('.absolute.top-0\\.5')).toBeNull();
    // Замок — знак перед кнопкой: место хвоста шире.
    expect(screen.getByLabelText('Количество экземпляров').className).toContain('pr-[calc(4.125rem+var(--field-mark,0px))]');
    // Происхождение диктор слышит вместе с полем, а пояснение замка — подсказкой поля, без второго чтения у значка.
    expect(screen.getByLabelText('Примечание').getAttribute('aria-describedby')).toContain('doc-Примечание-origin');
    expect(document.getElementById('doc-Примечание-origin')!.textContent).toContain('распознано со скана');
    expect(within(lockOnly).getByText('Заполняет модуль — вручную не правится')).toBeDefined();
    expect(within(lockOnly).queryByRole('img', { name: 'Заполняет модуль — вручную не правится' })).toBeNull();
  });

  it('читатель видит происхождение реквизита без кнопок привязки', async () => {
    renderTab(false);
    fireEvent.click(await screen.findByRole('button', { name: /Заполняются автоматически/ }));
    await screen.findAllByText(/значение распознано со скана/i);
    expect(screen.getByLabelText('Примечание').getAttribute('aria-describedby')).toContain('doc-Примечание-origin');
    expect(document.getElementById('doc-Примечание-origin')?.textContent).toContain('распознано со скана');
    expect(screen.queryAllByRole('button', { name: /привяз.*источник/i })).toEqual([]);
  });

  it('у редактируемого поля кнопка привязки осталась в углу ячейки', async () => {
    renderTab();
    const own = await screen.findByLabelText('Номер');
    const lens = await within(own.closest('.col-span-1') as HTMLElement).findByRole('button', { name: 'Привязать к источнику' });
    expect(lens.closest('.absolute.top-0\\.5')).not.toBeNull();
  });
});
