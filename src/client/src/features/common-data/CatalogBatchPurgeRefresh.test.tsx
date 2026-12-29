// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { CatalogResource } from '@/features/document-sets/catalog/CatalogResource';
import { apiClient } from '@/shared/api/client';
import { useRestoreFromFile } from '@/shared/api/backup';
import { useListDocumentTypes, useUpdateDocumentType, type DocumentTypeListItem } from '@/shared/api/documentTypes';
import { useSetRolePermissions } from '@/shared/api/roles';
import { SYSTEM_CATALOG_KEY, type SystemCatalog, type SystemCatalogType } from '@/shared/api/systemCatalog';
import { useChangeUserRoles } from '@/shared/api/users';
import type { CatalogScope, CommonDataEntry } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { SystemCommonDataPage } from './SystemCommonDataPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.clearAllMocks(); });

const typeId = 'unit';
const unitParent = 'unit-root';
const typeName = 'Подтип единицы';
const unitsEdit = 'core.units.edit';
const generalPermissions = ['core.catalog.read', 'core.catalog.purge', 'core.types.read'];
const menu = { name: `Очистка: ${typeName}` };

function deferred() {
  let resolve!: () => void;
  const promise = new Promise<void>(done => { resolve = done; });
  return { promise, resolve };
}

function LevelCatalog({ scope }: { scope: CatalogScope }) {
  const { data: types = [] } = useListDocumentTypes();
  return <CatalogResource scope={scope} scopeId="level" allDocTypes={types} />;
}

function catalogFixture(scope: CatalogScope) {
  const scopeId = scope === 'System' ? null : 'level';
  const row: CommonDataEntry = {
    id: 'metre', compositeTypeId: typeId, displayName: 'Метр', scope, scopeId,
    data: {}, archived: false, version: '1', aliases: [], createdAt: '', updatedAt: '',
  };
  const definition = (parentId: string | null, canPurgeBatch: boolean): DocumentTypeListItem => ({
    id: typeId, name: typeName, code: 'UnitSubtype', kind: 'Composite', parentId, canPurgeBatch,
    isAbstract: false, allowsProxy: false, module: 'core', storage: 'SharedObject', editLevel: 'Open',
    visibility: 'Shared', readChannels: [], schema: {}, pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
  });
  const projection = (type: DocumentTypeListItem, actions?: Pick<SystemCatalogType, 'editEditor' | 'archiveEditor'>): SystemCatalog => ({
    entries: [row], createTypeIds: [], workTypeRootId: null, workTypeTypeIds: [], groups: [], trees: [],
    types: [{ ...type, managed: false, editEditor: null, deleteEditor: null, archiveEditor: null, unarchiveEditor: null, ...actions }],
  });
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={cache}>{children}</QueryClientProvider>;
  const viewKey = scope === 'System' ? SYSTEM_CATALOG_KEY : ['document-types', 'all'];
  const readType = () => scope === 'System' ? cache.getQueryData<SystemCatalog>(viewKey)?.types[0]
    : cache.getQueryData<DocumentTypeListItem[]>(viewKey)?.[0];
  const openCatalog = () => render(<MemoryRouter initialEntries={[`/?type=${typeId}`]}><SnackbarProvider>
    {scope === 'System' ? <SystemCommonDataPage /> : <LevelCatalog scope={scope} />}
  </SnackbarProvider></MemoryRouter>, { wrapper });
  return { row, definition, projection, cache, wrapper, viewKey, readType, openCatalog };
}

it.each(['Construction', 'Section', 'Set', 'System'] as const)(
  'обновляет меню уровня %s после смены прав и семейства, даже если запросы ещё свежие', async scope => {
    let editUnits = true;
    let parentId: string | null = unitParent;
    const { row, definition, projection, cache, wrapper, viewKey, readType, openCatalog } = catalogFixture(scope);
    vi.mocked(apiClient.get).mockImplementation(async path => {
      if (path === '/account/access') {
        return { data: { permissions: editUnits ? [...generalPermissions, unitsEdit] : generalPermissions, modules: [] } };
      }
      if (path === '/document-types') return { data: [definition(parentId, parentId === null || editUnits)] };
      if (path === '/common-data/system-catalog') {
        return { data: projection(definition(parentId, parentId === null || editUnits)) };
      }
      if (path === '/common-data/purge-batch/available') return { data: { available: true, limit: 200 } };
      if (path === '/nomenclature/groups/context') return { data: { status: 'role-unavailable', types: [] } };
      return { data: [row] };
    });
    vi.mocked(apiClient.put).mockImplementation(async (path, payload) => {
      if (path === '/roles/operator/permissions') {
        editUnits = (payload as { permissions: string[] }).permissions.includes(unitsEdit);
      } else if (path === '/users/current/roles') {
        editUnits = (payload as { roles: string[] }).roles.includes('units-editor');
      } else if (path === '/document-types/unit') {
        parentId = (payload as { parentId: string | null }).parentId;
      }
      return { data: {} };
    });
    vi.mocked(apiClient.post).mockImplementation(async () => {
      parentId = null;
      return { data: {} };
    });
    const settings = renderHook(() => ({
      setPermissions: useSetRolePermissions(),
      changeRoles: useChangeUserRoles(),
      changeType: useUpdateDocumentType(),
      restore: useRestoreFromFile(),
    }), { wrapper });

    async function checkMenu(offered: boolean) {
      const page = openCatalog();
      await screen.findByText('Метр');
      await waitFor(() => expect(readType()?.canPurgeBatch).toBe(offered));
      if (offered) expect(await screen.findByRole('button', menu)).toBeTruthy();
      else expect(screen.queryByRole('button', menu)).toBeNull();
      page.unmount();
      expect(cache.getQueryState(viewKey)?.isInvalidated).toBe(false);
    }

    await checkMenu(true);
    await act(() => settings.result.current.setPermissions.mutateAsync({ name: 'operator', permissions: generalPermissions }));
    expect(cache.getQueryData(viewKey)).toBeUndefined();
    await checkMenu(false);

    await act(() => settings.result.current.changeRoles.mutateAsync({ id: 'current', roles: ['operator', 'units-editor'] }));
    expect(cache.getQueryData(viewKey)).toBeUndefined();
    await checkMenu(true);
    await act(() => settings.result.current.changeRoles.mutateAsync({ id: 'current', roles: ['operator'] }));
    await checkMenu(false);

    const changeParent = (parentId: string | null) => act(() => settings.result.current.changeType.mutateAsync({
      id: typeId, name: typeName, code: 'UnitSubtype', parentId,
    }));
    await changeParent(null);
    expect(cache.getQueryData(viewKey)).toBeUndefined();
    await checkMenu(true);
    await changeParent(unitParent);
    await checkMenu(false);
    await act(() => settings.result.current.restore.mutateAsync('ordinary-parent.zip'));
    expect(cache.getQueryData(viewKey)).toBeUndefined();
    await checkMenu(true);
  },
);

it.each(['Construction', 'System'] as const)(
  'не принимает запоздалое первое чтение уровня %s после сохранения роли', async scope => {
    const { row, definition, projection, wrapper, readType, openCatalog } = catalogFixture(scope);
    const role = deferred();
    const late = deferred();
    const viewPath = scope === 'System' ? '/common-data/system-catalog' : '/document-types';
    let reads = 0;
    let editUnits = true;
    vi.mocked(apiClient.get).mockImplementation(async (path) => {
      if (path === '/account/access') {
        return { data: { permissions: editUnits ? [...generalPermissions, unitsEdit] : generalPermissions, modules: [] } };
      }
      if (path === viewPath) {
        const type = definition(unitParent, editUnits);
        if (++reads === 1) await late.promise;
        return { data: scope === 'System' ? projection(type) : [type] };
      }
      if (path === '/document-types') return { data: [] };
      if (path === '/nomenclature/groups/context') return { data: { status: 'role-unavailable', types: [] } };
      if (path === '/common-data/purge-batch/available') return { data: { available: true, limit: 200 } };
      return { data: [row] };
    });
    vi.mocked(apiClient.put).mockImplementation(async () => {
      await role.promise;
      editUnits = false;
      return { data: {} };
    });
    const settings = renderHook(useSetRolePermissions, { wrapper });
    let save: Promise<unknown>;
    act(() => { save = settings.result.current.mutateAsync({ name: 'operator', permissions: generalPermissions }); });
    settings.unmount();
    openCatalog();
    await waitFor(() => expect(reads).toBe(1));
    await act(async () => { role.resolve(); });
    try {
      await waitFor(() => expect(readType()?.canPurgeBatch).toBe(false));
    } finally {
      await act(async () => { late.resolve(); await save; });
    }
    await screen.findByText('Метр');
    expect(reads).toBe(2);
    expect(readType()?.canPurgeBatch).toBe(false);
    expect(screen.queryByRole('button', menu)).toBeNull();
  },
);

it.each(['Construction', 'Section', 'Set'] as const)(
  'скрывает меню уровня %s после 503 при перечитывании семейства и восстанавливает после успешного чтения', async scope => {
    const { row, definition, cache, wrapper, viewKey, readType, openCatalog } = catalogFixture(scope);
    let parentId: string | null = null;
    let unavailable = false;
    vi.mocked(apiClient.get).mockImplementation(async path => {
      if (path === '/account/access') return { data: { permissions: generalPermissions, modules: [] } };
      if (path === '/document-types') {
        if (unavailable) throw Object.assign(new Error('Service unavailable'), { response: { status: 503 } });
        return { data: [definition(parentId, parentId === null)] };
      }
      if (path === '/common-data/purge-batch/available') return { data: { available: true, limit: 200 } };
      return { data: [row] };
    });
    vi.mocked(apiClient.put).mockImplementation(async () => {
      parentId = unitParent;
      unavailable = true;
      return { data: {} };
    });
    const page = openCatalog();
    await screen.findByRole('button', menu);
    page.unmount();

    const settings = renderHook(() => {
      useListDocumentTypes();
      return useUpdateDocumentType();
    }, { wrapper });
    await act(() => settings.result.current.mutateAsync({
      id: typeId, name: typeName, code: 'UnitSubtype', parentId: unitParent,
    }));
    expect(cache.getQueryState(viewKey)?.error).toMatchObject({ response: { status: 503 } });
    expect(readType()).toMatchObject({ parentId: null, canPurgeBatch: true });
    settings.unmount();

    openCatalog();
    await screen.findByText('Метр');
    expect(screen.queryByRole('button', menu)).toBeNull();
    await waitFor(() => expect(cache.getQueryState(viewKey)?.status).toBe('error'));
    expect(screen.queryByRole('button', menu)).toBeNull();

    unavailable = false;
    await act(() => cache.invalidateQueries({ queryKey: viewKey }));
    expect(readType()).toMatchObject({ parentId: unitParent, canPurgeBatch: false });
    expect(screen.queryByRole('button', menu)).toBeNull();
    parentId = null;
    await act(() => cache.invalidateQueries({ queryKey: viewKey }));
    expect(await screen.findByRole('button', menu)).toBeTruthy();
  },
);

it.each([true, false])('сохраняет выбор до свежего ответа с разрешением %s', async offered => {
  const { row, definition, wrapper, viewKey, cache, openCatalog } = catalogFixture('Construction');
  const role = deferred();
  const fresh = deferred();
  let saved = false;
  vi.mocked(apiClient.put).mockImplementation(async () => {
    await role.promise;
    saved = true;
    return { data: {} };
  });
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/account/access') return { data: { permissions: generalPermissions, modules: [] } };
    if (path === '/common-data/purge-batch/available') return { data: { available: true, limit: 200 } };
    if (path === '/document-types') {
      if (saved) await fresh.promise;
      return { data: [definition(null, !saved || offered)] };
    }
    return { data: [row] };
  });

  const settings = renderHook(useSetRolePermissions, { wrapper });
  let save: Promise<unknown>;
  act(() => { save = settings.result.current.mutateAsync({ name: 'operator', permissions: generalPermissions }); });
  settings.unmount();
  openCatalog();
  fireEvent.keyDown(await screen.findByRole('button', menu), { key: 'Enter' });
  fireEvent.click(await screen.findByRole('menuitem', { name: 'Выбрать записи для удаления с потерей ссылок' }));
  fireEvent.click(screen.getByRole('checkbox', { name: 'Метр' }));
  expect(screen.getByText('Выбрано: 1')).toBeTruthy();

  try {
    await act(async () => { role.resolve(); });
    await waitFor(() => expect(cache.getQueryState(viewKey)).toMatchObject({ isInvalidated: true, fetchStatus: 'fetching' }));
    expect(screen.queryByRole('button', { name: 'Удалить, потеряв ссылки…' })).toBeNull();
    expect(screen.queryByRole('button', menu)).toBeNull();
  } finally {
    await act(async () => { fresh.resolve(); await save; });
  }

  if (offered) {
    expect(await screen.findByText('Выбрано: 1')).toBeTruthy();
    expect(screen.getByRole<HTMLInputElement>('checkbox', { name: 'Метр' }).checked).toBe(true);
  } else {
    expect(screen.queryByText('Выбрано: 1')).toBeNull();
    expect(screen.queryByRole('button', menu)).toBeNull();
  }
});

it('сохраняет ошибку системного каталога и скрывает устаревшие действия до свежего GET', async () => {
  const { row, definition, projection, cache, wrapper, viewKey, openCatalog } = catalogFixture('System');
  const fresh = deferred();
  let reads = 0;
  const edit = { name: 'Редактировать «Метр»' };
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/account/access') return { data: { permissions: generalPermissions, modules: [] } };
    if (path === '/document-types') return { data: [definition(unitParent, true)] };
    if (path === '/nomenclature/groups/context') return { data: { status: 'role-unavailable', types: [] } };
    if (path === '/common-data/purge-batch/available') return { data: { available: true, limit: 200 } };
    if (path !== '/common-data/system-catalog') return { data: [row] };
    const read = ++reads;
    if (read === 2) throw Object.assign(new Error('Service unavailable'), { response: { status: 503 } });
    if (read === 3) await fresh.promise;
    const editor = read === 1 ? 'default' : null;
    return { data: projection(definition(unitParent, read === 1), { editEditor: editor, archiveEditor: editor }) };
  });
  vi.mocked(apiClient.put).mockResolvedValue({ data: {} });
  const settings = renderHook(useSetRolePermissions, { wrapper });
  openCatalog();
  await screen.findByRole('button', edit);

  await act(() => cache.refetchQueries({ queryKey: viewKey }));
  await screen.findByRole('alert');
  expect(screen.queryByRole('button', edit)).toBeNull();
  let save: Promise<unknown>;
  act(() => { save = settings.result.current.mutateAsync({ name: 'operator', permissions: generalPermissions }); });
  try {
    await waitFor(() => expect(reads).toBe(3));
    expect(screen.getByRole('alert')).toBeTruthy();
    expect(screen.queryByRole('button', edit)).toBeNull();
    expect(screen.queryByRole('button', menu)).toBeNull();
  } finally {
    await act(async () => { fresh.resolve(); await save; });
  }
  await screen.findByText('Метр');
  expect(screen.queryByRole('alert')).toBeNull();
  expect(screen.queryByRole('button', edit)).toBeNull();
  expect(screen.queryByRole('button', menu)).toBeNull();
});
