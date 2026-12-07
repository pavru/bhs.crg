import { useState } from 'react';
import { Button, IconButton } from '@/shared/ui/Button';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { Add, Archive, ChevronRight, Edit, Folder, FolderOpen, KeyboardArrowDown } from '@/shared/ui/icons';
import { groupPath, matches, within, type Group, type Position } from './model';

export function GroupTree({ groups, mode, selected, onChoose, onEdit, onCreate }: {
  groups: Group[];
  mode: 'filter' | 'manage';
  selected: string;
  onChoose: (id: string) => void;
  onEdit?: (group: Group) => void;
  onCreate?: () => void;
}) {
  const [expanded, setExpanded] = useState(new Set(['electric']));
  const [search, setSearch] = useState('');
  const searching = !!search.trim();
  const found = groups.filter(group => matches(groupPath(groups, group.id), search));

  function renderBranch(group: Group, depth: number) {
    const children = groups.filter(item => item.parent === group.id);
    const open = expanded.has(group.id);
    const path = groupPath(groups, group.id);
    return <li key={group.id}>
      <ListItem depth={depth} headline={group.name}
        supporting={group.parent ? <span className="block break-words">{path}</span> : undefined}
        icon={open && children.length ? FolderOpen : Folder} selected={selected === group.id}
        onClick={() => onChoose(group.id)}
        leadingAction={children.length && !searching ? <IconButton
          label={`${open ? 'Свернуть' : 'Раскрыть'} ${path}`}
          icon={open ? KeyboardArrowDown : ChevronRight} aria-expanded={open}
          onClick={() => setExpanded(current => {
            const next = new Set(current);
            if (next.has(group.id)) next.delete(group.id); else next.add(group.id);
            return next;
          })} /> : undefined}
        action={onEdit && <IconButton icon={Edit} label={`Изменить группу ${path}`} onClick={() => onEdit(group)} />} />
      {open && !searching && children.length > 0 && <ul>{children.map(child => renderBranch(child, depth + 1))}</ul>}
    </li>;
  }

  return <div className="space-y-3">
    <div className="space-y-2 px-2">
      <SearchInput ariaLabel="Поиск групп в дереве" placeholder="Название или полный путь" value={search} onChange={setSearch} />
      {onCreate && <Button variant="tonal" icon={<Icon icon={Add} size={18} />} onClick={onCreate}>Новая группа</Button>}
    </div>
    <nav aria-label="Дерево локальных групп">
      {mode === 'filter' && <>
        <ListItem headline="Все позиции" selected={!selected} onClick={() => onChoose('')} />
        <ListItem headline="Без группы" selected={selected === 'ungrouped'} onClick={() => onChoose('ungrouped')} />
      </>}
      {found.length > 0 ? <ul>
        {(searching ? found : groups.filter(group => !group.parent)).map(group => renderBranch(group, 0))}
      </ul> : <p className="px-4 py-3 text-body-medium text-on-surface-variant">
        {searching ? 'Группы по этому запросу не найдены.' : 'Локальных групп пока нет.'}
      </p>}
    </nav>
  </div>;
}

export function GroupEditor({ group, groups, rows, inDialog, onSave, onArchive, onCancel }: {
  group: Group;
  groups: Group[];
  rows: Position[];
  inDialog: boolean;
  onSave: (group: Group) => void;
  onArchive: () => void;
  onCancel: () => void;
}) {
  const [name, setName] = useState(group.name);
  const [parent, setParent] = useState(group.parent);
  const [archiveRequested, requestArchive] = useState(false);
  const parents = groups.filter(item => !group.id || !within(groups, item.id, group.id));
  const children = groups.filter(item => item.parent === group.id);
  const linked = rows.filter(row => row.groups.includes(group.id));
  const duplicate = groups.some(item => item.id !== group.id && item.parent === parent
    && item.name.toLocaleLowerCase('ru') === name.trim().toLocaleLowerCase('ru'));

  const changed = name.trim() !== group.name || parent !== group.parent;
  const canSave = changed && !!name.trim() && !duplicate;
  const save = () => onSave({ ...group, name: name.trim(), parent });
  const fields = <div className="space-y-4">
    <TextField label="Название группы" value={name} onChange={event => setName(event.currentTarget.value)}
      error={duplicate ? 'В этой ветке уже есть группа с таким названием.' : undefined} />
    <Select label="Родитель" emptyItem="Корневая группа" value={parent} onValueChange={setParent}>
      {parents.map(item => <SelectItem key={item.id} value={item.id}>{groupPath(groups, item.id)}</SelectItem>)}
    </Select>
    <p className="break-words text-body-medium text-on-surface-variant">
      {[groupPath(groups, parent), name.trim()].filter(Boolean).join(' / ') || 'Путь группы появится после ввода названия.'}
    </p>
    {group.id && <div className="space-y-2 border-t border-outline-variant pt-3">
      <Button danger icon={<Icon icon={Archive} size={18} />} onClick={() => requestArchive(true)}>Архивировать</Button>
      {archiveRequested && (children.length || linked.length ? <div role="alert" className="space-y-1 text-body-medium text-error">
        <p>Группа занята. Перенесите подгруппы и снимите назначения.</p>
        {!!children.length && <p>Подгруппы: {children.map(item => item.name).join(', ')}</p>}
        {!!linked.length && <p>Позиции: {linked.map(row => row.name).join(', ')}</p>}
      </div> : <div className="space-y-2">
        <p className="text-body-medium">Архивировать группу «{group.name}»?</p>
        <Button danger variant="outlined" onClick={onArchive}>Подтвердить архивирование</Button>
      </div>)}
    </div>}
  </div>;

  if (inDialog) return <Modal open title={group.id ? 'Изменить группу' : 'Новая группа'}
    isDirty={changed}
    onOpenChange={open => { if (!open) onCancel(); }}
    footer={<><ModalExit /><ModalPrimary disabled={!canSave} onClick={save}>Сохранить группу</ModalPrimary></>}>
    {fields}
  </Modal>;

  return <form className="space-y-4" onSubmit={event => {
    event.preventDefault();
    if (canSave) save();
  }}>
    {fields}
    <div className="flex flex-wrap justify-end gap-2">
      <Button onClick={onCancel}>Отмена</Button>
      <Button variant="filled" type="submit" disabled={!canSave}>Сохранить группу</Button>
    </div>
  </form>;
}
