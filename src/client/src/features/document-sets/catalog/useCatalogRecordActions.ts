import { useCan } from '@/shared/api/access';
import { ownDoorCode, recordWritePermission, useDeleteCommonDataEntry } from '@/shared/api/commonData';
import type { SystemCatalogType } from '@/shared/api/systemCatalog';
import type { CommonDataEntry, DocumentType } from '@/shared/api/types';
import { catalogEditor } from './catalogInstanceEditors';
import { useRecordArchive } from './useRecordArchive';

function ordinaryDoor(key: string | null | undefined) {
  return catalogEditor(key) === 'ordinary' ? key ?? null : null;
}

export function useCatalogRecordActions(
  types: DocumentType[],
  systemTypes?: ReadonlyMap<string, SystemCatalogType>,
) {
  const can = useCan();
  const remove = useDeleteCommonDataEntry();
  const doorOf = (entry: { compositeTypeId: string }) => ownDoorCode(entry.compositeTypeId, types);
  const typeOf = (entry: { compositeTypeId: string }) => systemTypes?.get(entry.compositeTypeId);
  const hasWritePermission = (entry: CommonDataEntry) => can.permission(recordWritePermission(doorOf(entry)));
  const canEdit = (entry: CommonDataEntry) => {
    if (!systemTypes) return hasWritePermission(entry);
    const editor = ordinaryDoor(typeOf(entry)?.editEditor);
    // Форма пишет по метаданным типа. Список каталога должен разрешать тот же редактор.
    return types.some(type => type.id === entry.compositeTypeId) && editor === (doorOf(entry) ?? 'default');
  };
  const deleteDoor = (entry: CommonDataEntry) => systemTypes
    ? ordinaryDoor(typeOf(entry)?.deleteEditor)
    : hasWritePermission(entry) ? doorOf(entry) ?? 'default' : null;
  const archive = useRecordArchive(types, systemTypes && ((entry, archived) =>
    ordinaryDoor(archived ? typeOf(entry)?.archiveEditor : typeOf(entry)?.unarchiveEditor)));
  const canArchive = (entry: CommonDataEntry) => archive.allowed(entry) && (!!systemTypes || hasWritePermission(entry));
  return {
    doorOf, canEdit, canArchive, archive,
    canDelete: (entry: CommonDataEntry) => deleteDoor(entry) !== null,
    archiveAction: (entry: CommonDataEntry) => canArchive(entry)
      ? (target: CommonDataEntry) => void archive.act(target, !target.archived) : undefined,
    deletePending: remove.isPending,
    removeEntry: (entry: CommonDataEntry) => {
      const door = deleteDoor(entry);
      if (door !== null)
        return remove.mutateAsync({ id: entry.id, doorCode: door === 'default' ? undefined : door, version: entry.version });
    },
  };
}
