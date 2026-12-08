import { useId, useState, type ReactNode } from 'react';
import { classificationGroupPath, type ClassificationGroup, type ClassificationGroupWrite } from '@/shared/api/classificationTrees';
import { Button } from '@/shared/ui/Button';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { apiError } from '@/shared/utils/apiError';

type GroupMutation<T> = {
  error: unknown;
  isError: boolean;
  isPending: boolean;
  mutate: (input: T, callbacks: { onSuccess: () => void; onError?: () => void }) => void;
};

export function ClassificationGroupEditor({ group, tree, initialParent, onClose, onArchive, onReload, save, archive, treeCode, trees, onTreeChange, parentsReady = true, parentsStatus }: {
  group: ClassificationGroup | null; tree: ClassificationGroup[]; initialParent: string;
  save: GroupMutation<ClassificationGroupWrite>; archive?: GroupMutation<ClassificationGroup>;
  onClose: () => void; onArchive?: (id: string) => void; onReload: (id: string) => Promise<void>;
  treeCode?: string; trees?: { code: string; label: string }[];
  onTreeChange?: (code: string) => void; parentsReady?: boolean; parentsStatus?: ReactNode;
}) {
  const formId = useId();
  const originalName = group?.name ?? '';
  const originalParent = group ? group.parentId ?? '' : initialParent;
  const [name, setName] = useState(originalName);
  const [parent, setParent] = useState(originalParent);
  const [confirm, setConfirm] = useState(false);
  const stale = ((save.error ?? archive?.error) as { response?: { data?: { code?: string } } } | undefined)
    ?.response?.data?.code === 'stale-group';
  const refusal = (archive?.error as { response?: { data?: {
    children?: { name: string }[];
    positions?: { name: string | null; archived: boolean }[];
  } } } | undefined)?.response?.data;
  const children = new Set(group ? [group.id] : []);
  for (const item of tree) if (item.parentId && children.has(item.parentId)) children.add(item.id);
  const busy = save.isPending || !!archive?.isPending;
  const canSave = !!name.trim() && parentsReady && !stale && !busy;
  return <Modal open title={group ? 'Изменить группу' : 'Новая группа'}
    isDirty={name !== originalName || parent !== originalParent} busy={busy}
    onOpenChange={open => { if (!open) onClose(); }}
    footer={<><ModalExit /><ModalPrimary form={formId} type="submit" disabled={!canSave}
      loading={save.isPending}>Сохранить группу</ModalPrimary></>}>
    <form id={formId} className="space-y-4" onSubmit={event => {
      event.preventDefault();
      if (canSave) save.mutate({ name, parentId: parent || null, id: group?.id, version: group?.version }, { onSuccess: onClose });
    }}>
      <TextField autoFocus label="Название группы" value={name} onChange={event => setName(event.currentTarget.value)} />
      {treeCode && trees && (group
        ? <TextField label="Дерево" value={trees.find(item => item.code === treeCode)?.label ?? treeCode} readOnly />
        : <Select label="Дерево" value={treeCode} onValueChange={code => { setParent(''); onTreeChange?.(code); }}>
          {trees.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}
        </Select>)}
      {parentsStatus}
      <Select disabled={!parentsReady} label="Родитель" emptyItem="Корневая группа" value={parent} onValueChange={setParent}>
        {tree.filter(item => !children.has(item.id)).map(item =>
          <SelectItem key={item.id} value={item.id}>{classificationGroupPath(item)}</SelectItem>)}
      </Select>
      {group && archive && <Button danger disabled={busy || stale} onClick={() => setConfirm(true)}>Архивировать</Button>}
      {group && archive && confirm && <div className="space-y-2 border-y border-outline-variant py-3">
        <p className="text-body-medium">Архивировать «{group.name}»?</p>
        <Button danger variant="outlined" disabled={save.isPending} loading={archive?.isPending} onClick={() => archive.mutate(group, {
          onSuccess: () => { onArchive?.(group.id); onClose(); },
          onError: () => setConfirm(false),
        })}>Подтвердить архивирование</Button>
        <Button onClick={() => setConfirm(false)} disabled={archive?.isPending}>Отмена архива</Button>
      </div>}
      {(save.isError || archive?.isError) && <div role="alert" className="space-y-1 text-body-medium text-error">
        <p>{apiError(save.error ?? archive?.error, 'Не удалось сохранить изменение группы')}</p>
        {!!refusal?.children?.length && <p>Подгруппы: {refusal.children.map(x => x.name).join(', ')}</p>}
        {!!refusal?.positions?.length && <p>Позиции: {refusal.positions.map(x =>
          `${x.name ?? 'Без названия'}${x.archived ? ' (в архиве)' : ''}`).join(', ')}</p>}
        {stale && group && <Button variant="outlined" onClick={() => void onReload(group.id)}>Перечитать группу</Button>}
      </div>}
    </form>
  </Modal>;
}
