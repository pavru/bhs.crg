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

function LevelCatalog({ scope }: { scope: CatalogScope }) {
  const { data: types = [] } = useListDocumentTypes();
  return <CatalogResource scope={scope} scopeId="level" allDocTypes={types} />;
}

it.each(['Construction', 'Section', 'Set', 'System'] as const)(
  'обновляет меню уровня %s после смены прав и семейства, даже если запросы ещё свежие', async scope => {
    let editUnits = true;
    let parentId: string | null = unitParent;
    const scopeId = scope === 'System' ? null : 'level';
    const row: CommonDataEntry = {
      id: 'metre', compositeTypeId: typeId, displayName: 'Метр', scope, scopeId,
      data: {}, archived: false, version: '1', aliases: [], createdAt: '', updatedAt: '',
    };
    const definition = (): DocumentTypeListItem => ({
      id: typeId, name: typeName, code: 'UnitSubtype', kind: 'Composite', parentId,
      canPurgeBatch: parentId === null || editUnits,
      isAbstract: false, allowsProxy: false, module: 'core', storage: 'SharedObject', editLevel: 'Open',
      visibility: 'Shared', readChannels: [], schema: {}, pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
    });
    vi.mocked(apiClient.get).mockImplementation(async path => {
      if (path === '/account/access') {
        return { data: { permissions: editUnits ? [...generalPermissions, unitsEdit] : generalPermissions, modules: [] } };
      }
      if (path === '/document-types') return { data: [definition()] };
      if (path === '/common-data/system-catalog') {
        return { data: { entries: [row], types: [definition()], createTypeIds: [], workTypeTypeIds: [], groups: [], trees: [] } };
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
    const cache = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
    const wrapper = ({ children }: PropsWithChildren) => <QueryClientProvider client={cache}>{children}</QueryClientProvider>;
    const viewKey = scope === 'System' ? SYSTEM_CATALOG_KEY : ['document-types', 'all'];
    const settings = renderHook(() => ({
      setPermissions: useSetRolePermissions(),
      changeRoles: useChangeUserRoles(),
      changeType: useUpdateDocumentType(),
      restore: useRestoreFromFile(),
    }), { wrapper });

    async function checkMenu(offered: boolean) {
      const page = render(<MemoryRouter initialEntries={[`/?type=${typeId}`]}><SnackbarProvider>
        {scope === 'System' ? <SystemCommonDataPage /> : <LevelCatalog scope={scope} />}
      </SnackbarProvider></MemoryRouter>, { wrapper });
      await screen.findByText('Метр');
      await waitFor(() => {
        const types = scope === 'System' ? cache.getQueryData<SystemCatalog>(viewKey)?.types
          : cache.getQueryData<DocumentTypeListItem[]>(viewKey);
        expect(types?.[0].canPurgeBatch).toBe(offered);
      });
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
