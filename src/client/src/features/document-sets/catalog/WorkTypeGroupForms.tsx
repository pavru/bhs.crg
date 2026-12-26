import { useState } from 'react';
import {
  groupPath, useSaveWorkTypeAssignments, useWorkTypeAssignments, useWorkTypeGroups,
  useWriteWorkTypeGroup, type WorkTypeGroup,
} from '@/shared/api/workTypeGroups';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Modal, ModalAction, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { apiError, isConflict } from '@/shared/utils/apiError';
import { toggleInSet } from '@/shared/utils/toggleInSet';

export function EditWorkTypeGroup({ group, groups, initialParent, onClose, onArchive }: {
  group: WorkTypeGroup | null; groups: WorkTypeGroup[]; initialParent: string;
  onClose: () => void; onArchive: (id: string) => void;
}) {
  const [name, setName] = useState(group?.name ?? '');
  const [parent, setParent] = useState(group ? group.parentId ?? '' : initialParent);
  const [confirmArchive, setConfirmArchive] = useState(false);
  const [selectedFormer, setSelectedFormer] = useState<string>();
  const [removing, setRemoving] = useState(false);
  const write = useWriteWorkTypeGroup();
  const busy = write.isPending || removing;
  const groupById = new Map(groups.map(item => [item.id, item]));
  const allowedParents = groups.filter(item => {
    for (let ancestor: WorkTypeGroup | undefined = item; ancestor;
      ancestor = ancestor.parentId ? groupById.get(ancestor.parentId) : undefined) {
      if (ancestor.id === group?.id) return false;
    }
    return true;
  });
  const dirty = group ? name !== group.name || parent !== (group.parentId ?? '') : !!name.trim();
  const stale = group && groups.find(item => item.id === group.id)?.version !== group.version;
  const blockers = (write.error as { response?: { data?: {
    children?: { id: string; name: string }[]; workTypes?: { id: string; name: string; formerMember?: boolean }[];
  } } })?.response?.data;
  function save() {
    const body = { name: name.trim(), parentId: parent || null };
    write.mutate(group ? { kind: 'update', group, ...body } : { kind: 'create', ...body }, { onSuccess: onClose });
  }
  function archive() {
    if (!group) return;
    if (!confirmArchive) { setConfirmArchive(true); return; }
    write.mutate({ kind: 'archive', group }, { onSuccess: () => { onArchive(group.id); onClose(); } });
  }

  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={group ? 'Редактировать группу' : 'Новая группа'}
    busy={busy} isDirty={dirty} footer={<>
      {group && <ModalAction disabled={!!stale} onClick={archive}>{confirmArchive ? 'Подтвердить архивирование' : 'В архив'}</ModalAction>}
      <ModalExit>Отмена</ModalExit>
      <ModalPrimary disabled={!name.trim() || !!stale} onClick={save}>Сохранить</ModalPrimary>
    </>}>
    <div className="space-y-3">
      <TextField autoFocus label="Название группы" value={name} onChange={event => setName(event.target.value)} maxLength={200} />
      <Select label="Родительская группа" value={parent} onValueChange={setParent} emptyItem="Верхний уровень">
        {allowedParents.map(item => <SelectItem key={item.id} value={item.id}>{groupPath(item)}</SelectItem>)}
      </Select>
      {confirmArchive && <p className="text-body-medium">Архивировать группу «{group?.name}»?</p>}
      {(write.isError || stale) && <p role="alert" className="text-body-medium text-error">
        {stale ? 'Группа изменилась. Откройте её снова.' : apiError(write.error, 'Группа не сохранена')}
      </p>}
      {!!blockers?.children?.length && <div>
        <h3 className="text-title-small">Дочерние группы</h3>
        <ul className="text-body-medium">{blockers.children.map(item => <li key={item.id}>
          {[...(group?.path ?? []), item.name].join(' / ')}
        </li>)}</ul>
      </div>}
      {!!blockers?.workTypes?.length && <div>
        <h3 className="text-title-small">Назначенные виды работ</h3>
        <ul className="space-y-2 text-body-medium">{blockers.workTypes.map(item => <li key={item.id}>
          {item.name}
          {group && item.formerMember && (selectedFormer === item.id
            ? <RemoveFormerAssignment id={item.id} groupId={group.id} onRemovingChange={setRemoving} />
            : <Button variant="text" disabled={busy} aria-label={`Снять прежнее назначение · ${item.name}`}
              onClick={() => setSelectedFormer(item.id)}>Снять прежнее назначение</Button>)}
        </li>)}</ul>
      </div>}
    </div>
  </Modal>;
}

function RemoveFormerAssignment({ id, groupId, onRemovingChange }: Readonly<{
  id: string; groupId: string; onRemovingChange: (removing: boolean) => void;
}>) {
  const assignments = useWorkTypeAssignments(id);
  const remove = useSaveWorkTypeAssignments(id);
  const [retryError, setRetryError] = useState<Error | null>(null);
  const current = assignments.data;
  const hasGroup = current?.groupIds.includes(groupId);
  const showReadError = assignments.isError && (!remove.isError || assignments.error === retryError);

  async function detach() {
    if (!current) return;
    onRemovingChange(true);
    try {
      await remove.mutateAsync({ version: current.version, groupIds: current.groupIds.filter(group => group !== groupId) });
    } catch {
      // Ошибку показывает строка назначения.
    } finally {
      onRemovingChange(false);
    }
  }

  if (assignments.isPending) return <output className="block">Читаем назначения…</output>;
  if (assignments.isError || remove.isError) return <div className="space-y-2">
    <p role="alert">{showReadError
      ? apiError(assignments.error, 'Не удалось прочитать назначения.')
      : apiError(remove.error, 'Не удалось снять назначение.')}</p>
    <Button variant="text" loading={assignments.isFetching} disabled={remove.isPending} onClick={async () => {
      const result = await assignments.refetch();
      // Только результат явного перечитывания может заменить отказ записи.
      setRetryError(result.error);
      if (result.isSuccess) remove.reset();
    }}>Перечитать назначения</Button>
  </div>;
  if (!hasGroup) return <output className="block">Назначение снято. Можно повторить архивирование.</output>;

  return <Button variant="text" loading={remove.isPending} disabled={assignments.isFetching}
    onClick={detach}>Подтвердить снятие</Button>;
}

export function WorkTypeMemberships({ id, name, canEdit }: { id: string; name: string; canEdit: boolean }) {
  const groups = useWorkTypeGroups();
  const assignments = useWorkTypeAssignments(id);
  const [editing, setEditing] = useState(false);
  const assigned = groups.data?.filter(group => assignments.data?.groupIds.includes(group.id));
  const error = groups.error ?? assignments.error;
  return <section aria-label="Группы вида работы" className="space-y-2">
    <h3 className="text-title-small">Группы</h3>
    {error ? <p role="alert" className="text-body-small text-error">{apiError(error, 'Назначения не загрузились')}</p>
      : !groups.data || !assignments.data ? <p role="status" className="text-body-small">Читаем назначения…</p>
      : assigned?.length ? <ul className="text-body-medium">{assigned.map(group => <li key={group.id}>{groupPath(group)}</li>)}</ul>
      : <p className="text-body-medium text-on-surface-variant">Без группы</p>}
    {canEdit && !!groups.data?.length && assignments.data && !error && !editing && <Button variant="text"
      onClick={async () => { if ((await assignments.refetch()).isSuccess) setEditing(true); }}>Изменить назначения</Button>}
    {editing && groups.data && assignments.data && <EditAssignments id={id} name={name} groups={groups.data}
      initial={assignments.data} onClose={() => setEditing(false)} />}
  </section>;
}

function EditAssignments({ id, name, groups, initial, onClose }: {
  id: string; name: string; groups: WorkTypeGroup[]; initial: { version: string; groupIds: string[] }; onClose: () => void;
}) {
  const [snapshot] = useState(initial);
  const [selected, setSelected] = useState(() => new Set(snapshot.groupIds));
  const save = useSaveWorkTypeAssignments(id);
  const dirty = selected.size !== snapshot.groupIds.length || snapshot.groupIds.some(groupId => !selected.has(groupId));
  const stale = isConflict(save.error);
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={`Группы · ${name}`}
    isDirty={dirty} busy={save.isPending} footer={<>
      <ModalExit>Отмена</ModalExit>
      <ModalPrimary disabled={!dirty || stale} onClick={() =>
        save.mutate({ groupIds: [...selected], version: snapshot.version }, { onSuccess: onClose })}>Сохранить</ModalPrimary>
    </>}>
    <fieldset className="space-y-2">
      <legend className="mb-2 text-body-small text-on-surface-variant">Назначения</legend>
      {groups.map(group => <Checkbox key={group.id} label={groupPath(group)} checked={selected.has(group.id)}
        onChange={() => setSelected(current => toggleInSet(current, group.id))} />)}
    </fieldset>
    {save.isError && <p role="alert" className="mt-3 text-body-medium text-error">
      {stale ? 'Назначения изменились. Откройте их снова.' : apiError(save.error, 'Назначения не сохранены')}
    </p>}
  </Modal>;
}
