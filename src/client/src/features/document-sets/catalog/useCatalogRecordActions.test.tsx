// @vitest-environment jsdom
import { act, renderHook } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { EMPLOYEE_CODE, WORK_TYPE_CODE } from '@/shared/api/commonData';
import type { SystemCatalogType } from '@/shared/api/systemCatalog';
import type { CommonDataEntry, DocumentType } from '@/shared/api/types';
import { useCatalogRecordActions } from './useCatalogRecordActions';

const mocks = vi.hoisted(() => ({ remove: vi.fn(), archive: vi.fn(), success: vi.fn(), apiError: vi.fn() }));
vi.mock('@/shared/api/access', () => ({ useCan: () => ({ permission: () => false }) }));
vi.mock('@/shared/ui/Snackbar', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/ui/Snackbar')>(),
  useSnackbar: () => ({ success: mocks.success, apiError: mocks.apiError }),
}));
vi.mock('@/shared/api/commonData', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/commonData')>(),
  useDeleteCommonDataEntry: () => ({ mutateAsync: mocks.remove, isPending: false }),
  useSetCommonDataArchive: () => ({ mutateAsync: mocks.archive, isPending: false }),
}));

const entry: CommonDataEntry = {
  id: 'entry', displayName: 'Запись', compositeTypeId: 'type', archived: false, version: '17',
  aliases: [], data: {}, scope: 'System', scopeId: null, createdAt: '', updatedAt: '',
};
const type: SystemCatalogType = {
  id: 'type', code: 'type', name: 'Тип', kind: 'Composite', managed: false,
  editEditor: null, deleteEditor: 'default', archiveEditor: WORK_TYPE_CODE, unarchiveEditor: 'default',
};
const withType = (summary: SystemCatalogType) => renderHook(() => useCatalogRecordActions([], new Map([[summary.id, summary]])));

afterEach(() => vi.resetAllMocks());

describe('Разрешения на операции с записью системного каталога', () => {
  it.each([EMPLOYEE_CODE, null])('разрешает форму при совпадении редактора с метаданными типа %s', ownDoorCode => {
    const schema = { id: type.id, code: 'Подтип', parentId: 'absent', ownDoorCode } as DocumentType;
    const editor = ownDoorCode ?? 'default';
    const summary = new Map([[type.id, { ...type, editEditor: editor }]]);
    const { result, rerender } = renderHook(({ types }) => useCatalogRecordActions(types, summary), {
      initialProps: { types: [schema] },
    });
    expect(result.current.doorOf(entry)).toBe(ownDoorCode ?? undefined);
    expect(result.current.canEdit(entry)).toBe(true);
    rerender({ types: [] });
    expect(result.current.canEdit(entry)).toBe(false);
  });

  it('использует отдельные двери и версию даже без схемы и права на правку', async () => {
    mocks.archive.mockResolvedValue({ version: '18' });
    const { result } = withType(type);
    expect(result.current.canEdit(entry)).toBe(false);
    expect(result.current.canDelete(entry)).toBe(true);
    expect(result.current.archiveAction(entry)).toBeDefined();
    await act(async () => { await result.current.removeEntry(entry); });
    await act(async () => { await result.current.archive.set(entry, true); });
    expect(mocks.remove).toHaveBeenCalledWith({ id: 'entry', doorCode: undefined, version: '17' });
    expect(mocks.archive).toHaveBeenCalledWith({ id: 'entry', archived: true, doorCode: WORK_TYPE_CODE, version: '17' });

    await act(async () => { await result.current.archive.set({ ...entry, archived: true, version: '18' }, false); });
    expect(mocks.archive).toHaveBeenLastCalledWith({ id: 'entry', archived: false, doorCode: undefined, version: '18' });
  });

  it('не заменяет удаление и архивирование незнакомым редактором на общий путь', async () => {
    const { result } = withType({ ...type, deleteEditor: 'module/editor', archiveEditor: 'classification-group' });
    expect(result.current.canDelete(entry)).toBe(false);
    expect(result.current.archiveAction(entry)).toBeUndefined();
    await act(async () => { await result.current.removeEntry(entry); });
    await act(async () => { await result.current.archive.set(entry, true); });
    expect(mocks.remove).not.toHaveBeenCalled();
    expect(mocks.archive).not.toHaveBeenCalled();
  });
});
