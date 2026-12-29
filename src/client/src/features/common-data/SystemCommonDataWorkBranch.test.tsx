// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { CatalogResource } from '@/features/document-sets/catalog/CatalogResource';
import { apiClient } from '@/shared/api/client';
import type { DocumentTypeListItem } from '@/shared/api/documentTypes';
import type { SystemCatalog, SystemCatalogType } from '@/shared/api/systemCatalog';
import type { CommonDataEntry } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { SystemCommonDataPage } from './SystemCommonDataPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));
const grants = vi.hoisted(() => ({ purge: false }));
vi.mock('@/shared/api/access', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/access')>(),
  useCan: () => ({ permission: (right: string) =>
    right === 'core.catalog.read' || right === 'core.worktypes.edit' || grants.purge && right === 'core.catalog.purge' }),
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

function openBranch(typeId: string, catalog = projection) {
  let assignment = { groupIds: [branchId], version: '1' };
  vi.mocked(apiClient.put).mockImplementation(async () => {
    assignment = { groupIds: [], version: '2' };
    return { data: assignment };
  });
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path === '/common-data/system-catalog') return { data: catalog };
    if (path === '/common-data/purge-batch/available') return { data: { available: true, limit: 200 } };
    if (path === '/work-types') return { data: [assigned, sibling] };
    if (path === '/work-types/groups') return {
      data: [{ id: branchId, name: 'Этаж', parentId: null, version: '1', path: ['Этаж'] }],
    };
    if (path === '/work-types/assigned/groups') return { data: assignment };
    if (path === '/nomenclature/groups/context') return { data: { status: 'role-unavailable', rootTypeId: null, types: [] } };
    return { data: [] };
  });
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<QueryClientProvider client={cache}><MemoryRouter initialEntries={[
    `/common-data?type=${typeId}&branch=${branchId}`,
  ]}><SnackbarProvider><SystemCommonDataPage /></SnackbarProvider></MemoryRouter></QueryClientProvider>);
}

afterEach(() => { cleanup(); vi.clearAllMocks(); grants.purge = false; });

it.each([false, true, undefined])('применяет разрешение пакетной очистки выбранного типа: %s', async canPurgeBatch => {
  grants.purge = true;
  const unitId = 'c65faf11-1a73-4286-bb58-d05ce1f926c6';
  const unitType = { ...type(unitId, 'Единицы измерения'), canPurgeBatch };
  openBranch(unitId, {
    ...projection,
    entries: [entry('unit', unitId, 'Метр')],
    types: [unitType],
    workTypeRootId: null,
    workTypeTypeIds: [],
  });
  expect(await screen.findByText('Метр')).toBeTruthy();
  const menu = { name: 'Очистка: Единицы измерения' };
  if (canPurgeBatch === false) {
    expect(screen.queryByRole('button', menu)).toBeNull();
    expect(vi.mocked(apiClient.get).mock.calls.some(([path]) => path === '/common-data/purge-batch/available')).toBe(false);
  } else {
    expect(await screen.findByRole('button', menu)).toBeTruthy();
  }
});

it.each(['Construction', 'Section', 'Set'] as const)('учитывает разрешение пакетной очистки на уровне %s', async scope => {
  grants.purge = true;
  const unit: DocumentTypeListItem = {
    id: 'uom', name: 'Подтип единицы', code: 'UnitSubtype', kind: 'Composite', canPurgeBatch: false,
    isAbstract: false, allowsProxy: false, parentId: 'root', module: 'core', storage: 'SharedObject', editLevel: 'Open',
    visibility: 'Shared', readChannels: [], schema: {}, pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
  };
  const other = { ...unit, id: 'other', name: 'Обычный тип', code: 'Other', canPurgeBatch: true };
  const scopeId = 'level';
  const rows = [entry('unit', unit.id, 'Метр'), entry('other-row', other.id, 'Строка')].map(row => ({
    ...row, scope, scopeId,
  }));
  vi.mocked(apiClient.get).mockImplementation(async path => ({
    data: path === '/common-data/purge-batch/available' ? { available: true, limit: 200 } : rows,
  }));
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={cache}><MemoryRouter initialEntries={['/?type=uom']}>
    <SnackbarProvider><CatalogResource scope={scope} scopeId={scopeId} allDocTypes={[unit, other]} /></SnackbarProvider>
  </MemoryRouter></QueryClientProvider>);

  expect(await screen.findByRole('button', { name: 'Редактировать «Метр»' })).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Очистка: Подтип единицы' })).toBeNull();
  expect(apiClient.get).not.toHaveBeenCalledWith('/common-data/purge-batch/available');
  fireEvent.click(within(screen.getByRole('complementary')).getByText('Обычный тип'));
  fireEvent.keyDown(await screen.findByRole('button', { name: 'Очистка: Обычный тип' }), { key: 'Enter' });
  expect(await screen.findByRole('menuitem', { name: 'Найти занятые выключенными модулями…' })).toBeTruthy();
  expect(screen.getByRole('menuitem', { name: 'Выбрать записи для удаления с потерей ссылок' })).toBeTruthy();
});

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

it('позволяет снять назначение явно выбранной карточки прежнего корня', async () => {
  openBranch(subtypeId, {
    ...projection,
    workTypeTypeIds: [rootId, siblingId],
    workTypeRecordTypeIds: [rootId, siblingId, subtypeId],
  });
  expect(await screen.findByRole('rowheader', { name: assignedName })).toBeTruthy();
  const groups = screen.getByRole('region', { name: 'Группы вида работы' });
  expect(await within(groups).findByText('Этаж')).toBeTruthy();
  fireEvent.click(within(groups).getByRole('button', { name: 'Изменить назначения' }));
  const dialog = await screen.findByRole('dialog', { name: `Группы · ${assignedName}` });
  fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Этаж' }));
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/work-types/assigned/groups', { groupIds: [] }, {
    headers: { 'If-Match': '1' },
  }));
  expect(await within(groups).findByText('Без группы')).toBeTruthy();
});
