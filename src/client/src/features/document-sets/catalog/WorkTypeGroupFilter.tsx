import { useState } from 'react';
import { groupPath, UNGROUPED, useWorkTypeGroups, type WorkTypeGroup } from '@/shared/api/workTypeGroups';
import { Button } from '@/shared/ui/Button';
import { ListItem } from '@/shared/ui/ListItem';
import { SideSheet } from '@/shared/ui/SideSheet';
import { apiError } from '@/shared/utils/apiError';
import { EditWorkTypeGroup } from './WorkTypeGroupForms';

export function WorkTypeGroupFilter({ branch, onPick, canEdit, initialOpen = false, sheetAvailable = true }: {
  branch: string; onPick: (branch: string) => void; canEdit: boolean; initialOpen?: boolean; sheetAvailable?: boolean;
}) {
  const [open, setOpen] = useState(initialOpen);
  const [editing, setEditing] = useState<WorkTypeGroup | null>();
  if (!sheetAvailable && open) setOpen(false);
  const groups = useWorkTypeGroups();
  const selected = groups.data?.find(group => group.id === branch);

  function pick(id: string) {
    onPick(id);
    setOpen(false);
  }

  async function edit(group: WorkTypeGroup | null) {
    if (group) {
      const { id } = group;
      const current = await groups.refetch();
      const fresh = current.isSuccess ? current.data.find(item => item.id === id) : undefined;
      if (!fresh) return;
      group = fresh;
    }
    setOpen(false);
    setEditing(group);
  }

  return <>
    <Button variant="outlined" aria-label="Группы видов работ" aria-expanded={open} onClick={() => setOpen(true)}>
      {branch === UNGROUPED ? 'Без группы' : selected ? groupPath(selected) : 'Группы'}
    </Button>
    <SideSheet variant="modal" open={open} onClose={() => setOpen(false)} title="Группы видов работ">
      {groups.isError
        ? <p role="alert" className="p-4 text-body-medium text-error">{apiError(groups.error, 'Группы не загрузились')}</p>
        : <nav aria-label="Дерево групп видов работ">
          <ListItem headline="Все виды работ" selected={branch === ''} onClick={() => pick('')} />
          <ListItem headline="Без группы" selected={branch === UNGROUPED} onClick={() => pick(UNGROUPED)} />
          {groups.data?.map(group => <ListItem key={group.id} headline={group.name} hint={groupPath(group)}
            title={groupPath(group)} depth={group.path.length - 1} selected={branch === group.id} onClick={() => pick(group.id)}
            action={canEdit ? <Button variant="text" aria-label={`Изменить группу ${groupPath(group)}`}
              disabled={groups.isFetching} onClick={() => void edit(group)}>Правка</Button> : undefined} />)}
        </nav>}
      {canEdit && groups.data && <div className="p-4">
        <Button variant="filled" onClick={() => void edit(null)}>Добавить группу</Button>
      </div>}
    </SideSheet>
    {editing !== undefined && groups.data && <EditWorkTypeGroup group={editing} groups={groups.data}
      initialParent={selected?.id ?? ''} onClose={() => setEditing(undefined)}
      onArchive={id => { if (id === branch) onPick(''); }} />}
  </>;
}
