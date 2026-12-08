import { useId, useState } from 'react';
import { StatusText } from '@/shared/ui/StatusText';
import { Button } from '@/shared/ui/Button';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { parentOptions, path, treeName, typeLabels, writableTrees, type RecordEntry, type Role } from './model';

export function RecordDetails({ entry, entries, editable, onEdit, onTree }: {
  entry: RecordEntry;
  entries: RecordEntry[];
  editable: boolean;
  onEdit: () => void;
  onTree: () => void;
}) {
  const parent = entries.find(item => item.id === entry.parent);
  const fields: [string, string][] = entry.type === 'group'
    ? [['Тип', typeLabels.group], ['Дерево', treeName(entry.tree)], ['Родитель', parent ? path(parent, entries) : 'Верхний уровень'], ['Путь', path(entry, entries)]]
    : [['Тип', typeLabels[entry.type]], ['Область', 'Система'], ...(entry.note ? [['Описание', entry.note] as [string, string]] : [])];

  return <>
    <div className="flex flex-wrap gap-2">
      {entry.type === 'group' && <StatusText>Управляется системой</StatusText>}
      {entry.archived && <StatusText>В архиве</StatusText>}
      {!editable && <StatusText>Только чтение</StatusText>}
    </div>
    <dl className="grid gap-3 py-5 sm:grid-cols-2">
      {fields.map(([label, value]) => <div key={label}>
        <dt className="text-label-medium text-on-surface-variant">{label}</dt>
        <dd className="text-body-medium break-words">{value}</dd>
      </div>)}
    </dl>
    <div className="flex flex-wrap gap-2">
      {editable && <Button variant="filled" onClick={onEdit}>Изменить</Button>}
      {entry.type === 'group' && <Button variant="outlined" onClick={onTree}>Открыть в дереве</Button>}
    </div>
  </>;
}

export function RecordEditor({ initial, entries, role, modal, onSave, onClose }: {
  initial: RecordEntry;
  entries: RecordEntry[];
  role: Role;
  modal: boolean;
  onSave: (entry: RecordEntry) => void;
  onClose: () => void;
}) {
  const [draft, setDraft] = useState(initial);
  const id = useId();
  const group = initial.type === 'group';
  const choices = writableTrees(role);
  const title = group ? initial.id ? 'Изменить группу' : 'Новая группа'
    : initial.id ? 'Редактировать запись' : 'Новая запись';
  const dirty = Object.keys(draft).some(key => draft[key as keyof RecordEntry] !== initial[key as keyof RecordEntry]);
  const valid = !!draft.name.trim() && (!group || choices.some(tree => tree.id === draft.tree));

  const fields = <form id={id} className="space-y-4" onSubmit={event => {
    event.preventDefault();
    if (valid) onSave({ ...draft, name: draft.name.trim() });
  }}>
    {group && (initial.id
      ? <TextField label="Дерево" value={treeName(draft.tree)} readOnly />
      : <Select label="Дерево" value={draft.tree} emptyItem="Выберите дерево" onValueChange={tree => {
        setDraft(current => ({ ...current, tree, parent: '' }));
      }}>
        {choices.map(tree => <SelectItem key={tree.id} value={tree.id}>{tree.label}</SelectItem>)}
      </Select>)}
    <TextField autoFocus label={group ? 'Название группы' : 'Название записи'}
      value={draft.name} onChange={event => setDraft({ ...draft, name: event.currentTarget.value })} />
    {group
      ? <Select label="Родительская группа" value={draft.parent} emptyItem="Верхний уровень" disabled={!draft.tree}
          onValueChange={parent => setDraft({ ...draft, parent })}>
        {parentOptions(draft, entries).map(parent => <SelectItem key={parent.id} value={parent.id}>{path(parent, entries)}</SelectItem>)}
      </Select>
      : <TextField label="Описание" value={draft.note ?? ''}
          onChange={event => setDraft({ ...draft, note: event.currentTarget.value })} />}
  </form>;

  if (modal) return <Modal open title={title} isDirty={dirty}
    onOpenChange={open => { if (!open) onClose(); }}
    footer={<><ModalExit /><ModalPrimary form={id} type="submit" disabled={!valid}>Сохранить</ModalPrimary></>}>
    {fields}
  </Modal>;

  return <section aria-label={title} className="space-y-4">
    <h2 className="text-title-large">{title}</h2>
    {fields}
    <div className="flex flex-wrap gap-2">
      <Button variant="filled" form={id} type="submit" disabled={!valid}>Сохранить</Button>
      <Button onClick={onClose}>Отмена</Button>
    </div>
  </section>;
}
