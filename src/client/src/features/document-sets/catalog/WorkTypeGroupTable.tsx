import { workTypeChoice } from '@/shared/api/planningMatches';
import { groupPath, useWorkTypeGroupMemberships, useWorkTypeGroups } from '@/shared/api/workTypeGroups';
import type { CatalogScope, CommonDataEntry } from '@/shared/api/types';
import { ArchivedMark } from '@/shared/ui/ArchivedMark';
import { ArchivedRows } from '@/shared/ui/ArchivedRows';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { apiError } from '@/shared/utils/apiError';
import { ObjectRowActions, ProxyRoleMarker } from './ObjectsByTypeList';

export function WorkTypeGroupTable({
  entries, scope, scopeId, inspectedId, onInspect, forceArchiveOpen, resolvePool, onOpenProxy,
  canDelete, onDelete, deleteDisabled, archiveAction, archiveDisabled,
}: {
  entries: CommonDataEntry[]; scope: CatalogScope; scopeId: string | null;
  inspectedId?: string; onInspect: (entry: CommonDataEntry) => void; forceArchiveOpen: boolean;
  resolvePool: CommonDataEntry[]; onOpenProxy: (entry: CommonDataEntry) => void;
  canDelete: (entry: CommonDataEntry) => boolean; onDelete: (entry: CommonDataEntry) => void; deleteDisabled: boolean;
  archiveAction: (entry: CommonDataEntry) => ((entry: CommonDataEntry) => void) | undefined; archiveDisabled: boolean;
}) {
  const groups = useWorkTypeGroups();
  const assignments = useWorkTypeGroupMemberships(scope, scopeId);
  const orderedPaths = new Map(groups.data?.map((group, index) => [group.id, { path: groupPath(group), index }]));
  const byWork = new Map<string, string[]>();
  for (const { workTypeId, groupId } of assignments.data ?? []) {
    const ids = byWork.get(workTypeId);
    if (ids) ids.push(groupId);
    else byWork.set(workTypeId, [groupId]);
  }
  const error = groups.error ?? assignments.error;
  const loading = groups.isPending || assignments.isPending;
  const columns: DataGridColumn<CommonDataEntry>[] = [
    { key: 'code', label: 'Код', cell: entry => workTypeChoice(entry).code },
    {
      key: 'name', label: 'Вид работы', rowHeader: true, wrap: true,
      cell: entry => <>
        {entry.displayName} {entry.archived && <ArchivedMark />}
        <ProxyRoleMarker entry={entry} siblings={entries} resolvePool={resolvePool} onOpen={onOpenProxy} />
      </>,
    },
    { key: 'unit', label: 'Ед.', cell: entry => workTypeChoice(entry).unitName },
    {
      key: 'groups', label: 'Группы', wrap: true,
      cell: entry => {
        if (error || loading) return '—';
        const links = byWork.get(entry.id);
        if (!links?.length) return 'Без группы';
        const paths = links.map(id => orderedPaths.get(id))
          .sort((a, b) => (a?.index ?? orderedPaths.size) - (b?.index ?? orderedPaths.size));
        return paths.map(item => item?.path ?? 'Группа недоступна').join(' · ');
      },
    },
  ];
  if (entries.some(entry => canDelete(entry) || archiveAction(entry))) columns.push({
    key: 'actions', label: 'Действия', cell: entry => <div className="flex items-center gap-1">
      <ObjectRowActions entry={entry} onArchive={archiveAction(entry)} archiveDisabled={archiveDisabled}
        onDelete={canDelete(entry) ? onDelete : undefined} deleteDisabled={deleteDisabled} />
    </div>,
  });
  const live = entries.filter(entry => !entry.archived);
  const archived = entries.filter(entry => entry.archived);
  const grid = (rows: CommonDataEntry[]) => <DataGrid rows={rows} columns={columns} framed={false}
    density="compact" rowKey={entry => entry.id} rowOpen={entry => entry.id === inspectedId} onRowOpen={onInspect} />;

  return <>
    {error ? <p role="alert" className="px-4 py-2 text-body-small text-error">{apiError(error, 'Группы не загрузились')}</p>
      : loading ? <p role="status" className="px-4 py-2 text-body-small">Читаем группы…</p> : null}
    {live.length > 0 ? grid(live) : <p className="px-4 py-3 text-body-medium text-on-surface-variant">Действующих записей нет.</p>}
    <ArchivedRows count={archived.length} forceOpen={forceArchiveOpen}>
      {archived.length > 0 && grid(archived)}
    </ArchivedRows>
  </>;
}
