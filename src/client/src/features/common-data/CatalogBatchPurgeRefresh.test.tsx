// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, render, renderHook, screen, waitFor } from '@testing-library/react';
import type { PropsWithChildren } from 'react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { CatalogResource } from '@/features/document-sets/catalog/CatalogResource';
import { apiClient } from '@/shared/api/client';
import { useRestoreFromFile } from '@/shared/api/backup';
import { useListDocumentTypes, useUpdateDocumentType, type DocumentTypeListItem } from '@/shared/api/documentTypes';
import { useSetRolePermissions } from '@/shared/api/roles';
import { SYSTEM_CATALOG_KEY, type SystemCatalog } from '@/shared/api/systemCatalog';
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
  const projection = (type: DocumentTypeListItem) => ({
    entries: [row], types: [type], createTypeIds: [], workTypeTypeIds: [], groups: [], trees: [],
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
    expect(readType()).toMatchObject({ parentId: null, canPurgeBatch: false });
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
