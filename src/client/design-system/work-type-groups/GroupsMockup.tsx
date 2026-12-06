import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { PageHeader } from '@/shared/ui/PageHeader';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { SideSheet } from '@/shared/ui/SideSheet';
import { TextField } from '@/shared/ui/TextField';
import { groupPath, inBranch, initialGroups, initialRows, type Group, type WorkType } from './model';

type Variant = 'a' | 'b' | 'c';
const names = { a: 'А · Таблица и дерево справа', b: 'Б · Фильтр и управление в окне', c: 'В · Ветки с карточкой вида' };
const noGroup = 'ungrouped';

export function GroupsMockup({ variant }: { variant: Variant }) {
  const [groups, setGroups] = useState(initialGroups);
  const [rows, setRows] = useState(initialRows);
  const [branch, setBranch] = useState('');
  const [search, setSearch] = useState('');
  const [active, setActive] = useState('cable');
  const [manage, setManage] = useState(false);
  const [tree, setTree] = useState(() => new URLSearchParams(location.search).get('tree') === 'open');
  const [editing, setEditing] = useState<Group>();
  const [assigning, setAssigning] = useState<WorkType>();
  const [picker, setPicker] = useState(false);
  const [readonly, setReadonly] = useState(false);
  const [message, setMessage] = useState('');
  const activeGroups = groups.filter(group => !group.archived);
  const shown = rows.filter(row => {
    const matchesBranch = !branch || (branch === noGroup ? row.groups.length === 0
      : row.groups.some(id => inBranch(groups, id, branch)));
    const term = search.trim().toLocaleLowerCase('ru');
    return matchesBranch && `${row.code} ${row.name}`.toLocaleLowerCase('ru').includes(term);
  });
  const selected = shown.find(row => row.id === active) ?? shown[0];
  const trail = (id: string) => groupPath(groups, id).join(' / ');
  const pathList = (row: WorkType) => row.groups.length ? row.groups.map(trail).join(' · ') : 'Без группы';

  function chooseBranch(id: string) {
    setBranch(id);
    setTree(false);
  }

  function finish(row: WorkType) {
    setPicker(false);
    setMessage(`В смете выбран вид «${row.name}», ${row.unit}.`);
  }

  function table(pick: (row: WorkType) => void, action: string) {
    const columns: DataGridColumn<WorkType>[] = [
      { key: 'code', label: 'Код', cell: row => row.code },
      { key: 'name', label: 'Вид работы', rowHeader: true, wrap: true, cell: row => row.name },
      { key: 'unit', label: 'Ед.', cell: row => row.unit },
      { key: 'groups', label: 'Группы', wrap: true, cell: pathList },
      { key: 'action', label: 'Действие', cell: row => <Button variant="text"
        onClick={() => pick(row)} aria-label={`${action} — ${row.name}`}>{action}</Button> },
    ];
    return <DataGrid rows={shown} columns={columns} rowKey={row => row.id} density="compact" />;
  }

  const branchSelect = <Select variant="chip" aria-label="Ветка" emptyItem="Все группы" value={branch} onValueChange={setBranch}>
    <SelectItem value={noGroup}>Без группы</SelectItem>
    {activeGroups.map(group => <SelectItem key={group.id} value={group.id}>{trail(group.id)}</SelectItem>)}
  </Select>;
  const groupTree = (visible: Group[]) => <>
    <ListItem headline="Все виды работ" selected={branch === ''} onClick={() => chooseBranch('')} />
    <ListItem headline="Без группы" selected={branch === noGroup} onClick={() => chooseBranch(noGroup)} />
    {visible.map(group => <ListItem key={group.id} headline={group.name}
      depth={Math.max(0, groupPath(groups, group.id).length - 1)} hint={trail(group.id)}
      selected={branch === group.id} onClick={() => chooseBranch(group.id)}
      action={!readonly ? <Button variant="text" onClick={() => setEditing(group)}
        aria-label={`Изменить группу ${trail(group.id)}`}>Правка</Button> : undefined} />)}
  </>;
  const card = (row: WorkType) => <section aria-label="Карточка вида работы" className="space-y-3 rounded-lg border border-outline-variant p-4">
    <h2 className="text-title-medium">{row.name}</h2>
    <p className="text-body-medium text-on-surface-variant">{row.code} · {row.unit}</p>
    <h3 className="text-title-small">Группы</h3>
    {row.groups.length ? <ul className="space-y-1 text-body-medium">{row.groups.map(id => <li key={id}>{trail(id)}</li>)}</ul>
      : <p className="text-body-medium text-on-surface-variant">Без группы</p>}
    {!readonly && <Button variant="filled" onClick={() => setAssigning(row)}>Изменить назначения</Button>}
  </section>;

  return <main className="mx-auto max-w-screen-2xl space-y-4 p-4 text-on-surface md:p-6">
    <PageHeader title="Виды работ" subtitle="Общие данные · Классификатор"
      actions={<><Button variant="text" onClick={() => setReadonly(!readonly)} aria-pressed={readonly}>Режим просмотра</Button>
        <Button variant="outlined" onClick={() => setPicker(true)}>Выбор в смете</Button>
        {!readonly && <Button variant="filled" onClick={() => setManage(true)}>Управление группами</Button>}</>} />
    <nav aria-label="Варианты компоновки" className="flex flex-wrap gap-2">
      {Object.entries(names).map(([key, title]) => <a key={key} href={`?page=${key}`}
        aria-current={key === variant ? 'page' : undefined}
        className={`focus-ring rounded-full px-3 py-2 text-label-large ${key === variant ? 'bg-secondary-container text-on-secondary-container' : 'text-primary'}`}>{title}</a>)}
    </nav>
    {message && <p role="status" className="text-body-medium text-on-surface-variant">{message}</p>}
    <div className="flex flex-wrap items-center gap-3">
      <SearchInput value={search} onChange={setSearch} placeholder="Наименование или код" />
      {variant !== 'a' && branchSelect}
      <p className="text-body-small text-on-surface-variant">Видов работ: {shown.length}</p>
      {variant === 'a' && <Button className="ml-auto" variant="outlined" onClick={() => setTree(true)}>
        {branch === noGroup ? 'Без группы' : branch ? trail(branch) : 'Группы'}
      </Button>}
    </div>
    {variant === 'a' && <>
      <div className="min-w-0 space-y-3">{table(row => setActive(row.id), 'Открыть')}{selected && card(selected)}</div>
      <SideSheet variant="modal" open={tree} onClose={() => setTree(false)} title="Группы видов работ">
        <nav aria-label="Дерево групп">{groupTree(activeGroups)}</nav>
      </SideSheet>
    </>}
    {variant === 'b' && <div className="space-y-3">
      {table(row => readonly ? setActive(row.id) : setAssigning(row), readonly ? 'Открыть' : 'Назначения')}
      {readonly && selected && card(selected)}
    </div>}
    {variant === 'c' && <div className="grid items-start gap-4 lg:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
      <div className="min-w-0 rounded-lg border border-outline-variant">
        {shown.map(row => <ListItem key={row.id} headline={row.name} supporting={`${row.code} · ${row.unit} · ${pathList(row)}`}
          selected={row.id === selected?.id} onClick={() => setActive(row.id)} />)}
      </div>
      {selected && card(selected)}
    </div>}
    {picker && <Modal open wide nothingToLose title="Вид работы для сметной позиции" onOpenChange={open => { if (!open) setPicker(false); }}>
      <div className="space-y-3">
        <div className="flex flex-wrap items-center gap-3">{branchSelect}
          <SearchInput value={search} onChange={setSearch} placeholder="Наименование или код вида" /></div>
        {table(finish, 'Выбрать')}
      </div>
    </Modal>}
    {manage && <Modal open wide nothingToLose title="Управление группами видов работ"
      onOpenChange={open => { if (!open) setManage(false); }}
      footer={<><ModalExit>Закрыть</ModalExit><ModalPrimary onClick={() => setEditing({ id: '', name: '', parent: null })}>Добавить группу</ModalPrimary></>}>
      {groupTree(activeGroups)}
    </Modal>}
    {assigning && <Assignments row={assigning} groups={activeGroups} onClose={() => setAssigning(undefined)}
      onSave={groupIds => {
        setRows(current => current.map(row => row.id === assigning.id ? { ...row, groups: groupIds } : row));
        setMessage(`У вида «${assigning.name}» групп: ${groupIds.length}.`); setAssigning(undefined);
      }} />}
    {editing && <EditGroup group={editing} groups={activeGroups} rows={rows} onClose={() => setEditing(undefined)}
      onSave={group => {
        setGroups(current => group.id ? current.map(item => item.id === group.id ? group : item)
          : [...current, { ...group, id: `group-${current.length + 1}` }]);
        setEditing(undefined);
      }} />}
  </main>;
}

function Assignments({ row, groups, onClose, onSave }: {
  row: WorkType; groups: Group[]; onClose: () => void; onSave: (ids: string[]) => void;
}) {
  const [selected, setSelected] = useState(new Set(row.groups));
  return <Modal open wide title={`Группы · ${row.name}`} onOpenChange={open => { if (!open) onClose(); }}
    footer={<><ModalExit /><ModalPrimary onClick={() => onSave([...selected])}>Сохранить</ModalPrimary></>}>
    <p className="mb-3 text-body-medium text-on-surface-variant">Выбрано групп: {selected.size}</p>
    <div className="space-y-2">{groups.map(group =>
      <Checkbox key={group.id} label={groupPath(groups, group.id).join(' / ')} checked={selected.has(group.id)}
        onChange={checked => setSelected(previous => {
          const next = new Set(previous);
          if (checked) next.add(group.id); else next.delete(group.id);
          return next;
        })} />)}</div>
  </Modal>;
}

function EditGroup({ group, groups, rows, onClose, onSave }: {
  group: Group; groups: Group[]; rows: WorkType[]; onClose: () => void; onSave: (group: Group) => void;
}) {
  const [name, setName] = useState(group.name);
  const [parent, setParent] = useState(group.parent ?? '');
  const [error, setError] = useState(false);
  const children = groups.filter(item => item.parent === group.id);
  const linked = rows.filter(row => row.groups.includes(group.id));
  const options = groups.filter(item => !group.id || !inBranch(groups, item.id, group.id));
  return <Modal open title={group.id ? 'Правка группы' : 'Новая группа'} onOpenChange={open => { if (!open) onClose(); }}
    footer={<><ModalExit /><ModalPrimary disabled={!name.trim()}
      onClick={() => onSave({ ...group, name: name.trim(), parent: parent || null })}>Сохранить</ModalPrimary></>}>
    <div className="space-y-3">
      <TextField label="Название группы" value={name} onChange={event => setName(event.currentTarget.value)} />
      <Select label="Родитель" emptyItem="Корневая группа" value={parent} onValueChange={setParent}>
        {options.map(item => <SelectItem key={item.id} value={item.id}>{groupPath(groups, item.id).join(' / ')}</SelectItem>)}
      </Select>
      {group.id && <Button variant="text" onClick={() => {
        if (children.length || linked.length) setError(true); else onSave({ ...group, archived: true });
      }}>Архивировать</Button>}
      {error && <div role="alert" className="space-y-1 text-body-medium text-error">
        <p>Перед архивированием перенесите подгруппы и снимите назначения.</p>
        {children.length > 0 && <p>Подгруппы: {children.map(item => item.name).join(', ')}</p>}
        {linked.length > 0 && <p>Назначенные виды: {linked.map(row => row.name).join(', ')}</p>}
      </div>}
    </div>
  </Modal>;
}
