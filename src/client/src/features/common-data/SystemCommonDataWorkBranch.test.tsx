// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { SystemCatalog, SystemCatalogType } from '@/shared/api/systemCatalog';
import type { CommonDataEntry } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { SystemCommonDataPage } from './SystemCommonDataPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn() } }));
vi.mock('@/shared/api/access', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/access')>(),
  useCan: () => ({ permission: (right: string) => right === 'core.catalog.read' }),
}));

const rootId = '93b1a04e-aa9a-4a2d-b897-6bc72d054e41';
const subtypeId = '294931fd-f91a-4506-8fde-57e7f8458e41';
const siblingId = '73d290e2-90cf-4ba0-9b76-b9f786221929';
const branchId = '8283ca27-81f9-43fd-a738-683803a738d8';
const assignedName = 'Назначенная запись подтипа';
const siblingName = 'Назначенная запись соседнего подтипа';
const unassignedName = 'Запись вне ветки';

function entry(id: string, compositeTypeId: string, displayName: string): CommonDataEntry {
  return {
    id, compositeTypeId, displayName, data: {}, scope: 'System', scopeId: null, archived: false, version: '1',
    aliases: [], createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z',
  };
}

function type(id: string, name: string): SystemCatalogType {
  return { id, name, code: id, kind: 'Composite', managed: false,
    editEditor: null, deleteEditor: null, archiveEditor: null, unarchiveEditor: null };
}

const assigned = entry('assigned', subtypeId, assignedName);
const sibling = entry('sibling', siblingId, siblingName);
const projection: SystemCatalog = {
  entries: [assigned, sibling, entry('unassigned', subtypeId, unassignedName)],
  types: [type(subtypeId, 'Монтаж'), type(siblingId, 'Наладка')],
  workTypeRootId: rootId, workTypeTypeIds: [rootId, subtypeId, siblingId], createTypeIds: [], groups: [], trees: [],
};

function openBranch(typeId: string) {
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/common-data/system-catalog') return { data: projection };
    if (path === '/work-types') return { data: [assigned, sibling] };
    if (path === '/work-types/groups') return {
      data: [{ id: branchId, name: 'Этаж', parentId: null, version: '1', path: ['Этаж'] }],
    };
    if (path === '/work-types/assigned/groups') return { data: { groupIds: [branchId], version: '1' } };
    if (path === '/nomenclature/groups/context') return { data: { status: 'role-unavailable', rootTypeId: null, types: [] } };
    return { data: [] };
  });
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<QueryClientProvider client={cache}><MemoryRouter initialEntries={[
    `/common-data?type=${typeId}&branch=${branchId}`,
  ]}><SnackbarProvider><SystemCommonDataPage /></SnackbarProvider></MemoryRouter></QueryClientProvider>);
}

afterEach(() => { cleanup(); vi.clearAllMocks(); });

it.each([rootId, '__work-type__'])('читает общую ветку %s без схемы и экземпляров корня', async typeId => {
  openBranch(typeId);
  expect(await screen.findByRole('rowheader', { name: assignedName })).toBeTruthy();
  expect(screen.getByRole('rowheader', { name: siblingName })).toBeTruthy();
  expect(screen.queryByText(unassignedName)).toBeNull();
  expect(apiClient.get).toHaveBeenCalledWith('/work-types', {
    params: { purpose: 'display', scope: 'System', scopeId: null, groupId: branchId },
  });
  expect(vi.mocked(apiClient.get).mock.calls.some(([path]) => path === '/document-types')).toBe(false);
});

it('сохраняет точный отбор подтипа внутри ветки', async () => {
  openBranch(subtypeId);
  expect(await screen.findByRole('rowheader', { name: assignedName })).toBeTruthy();
  expect(screen.queryByText(siblingName)).toBeNull();
  expect(screen.queryByText(unassignedName)).toBeNull();
});
