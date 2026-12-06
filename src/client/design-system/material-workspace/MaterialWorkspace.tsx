import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { PageHeader } from '@/shared/ui/PageHeader';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { TextField } from '@/shared/ui/TextField';
import {
  catalog, quantity, sampleGroups, sourceLabels, statusLabels, statusOf, total,
  type MaterialGroup, type Occurrence,
} from './model';

type Variant = 'a' | 'b' | 'c';
type Scope = 'group' | 'occurrence';
const variants = { a: 'А · Таблица с раскрытием', b: 'Б · Список и карточка', c: 'В · Полноэкранный мастер' };
const pageSize = 12;

function GroupStatus({ occurrences }: { occurrences: Occurrence[] }) {
  const status = statusOf(occurrences);
  const tone = status === 'mixed' ? 'error' : status === 'matched' ? 'success' : status === 'partial' ? 'warning' : 'neutral';
  const unmatched = occurrences.filter(item => !item.target).length;
  return <>
    <StatusText tone={tone}>{statusLabels[status]}</StatusText>
    {status === 'mixed' && unmatched > 0 && <StatusText tone="warning">Без привязки: {unmatched}</StatusText>}
  </>;
}

function Occurrences({ items, unit, onRow, onEdit }: {
  items: Occurrence[]; unit: string; onRow: (item: Occurrence) => void; onEdit?: (item: Occurrence) => void;
}) {
  const columns: DataGridColumn<Occurrence>[] = [
    { key: 'row', label: 'Строка ЛСР', rowHeader: true, wrap: true, cell: item =>
      <div>
        <Button variant="text" onClick={() => onRow(item)}>№ {item.row}</Button>
        <div className="text-body-small text-on-surface-variant">{item.section}</div>
      </div> },
    { key: 'source', label: 'Источник', wrap: true, cell: item =>
      <div>{sourceLabels[item.source]}<div className="text-body-small text-on-surface-variant">{item.code}</div></div> },
    { key: 'quantity', label: 'Количество', cell: item => quantity(item.quantity, unit) },
    { key: 'target', label: 'Текущая карточка', wrap: true, cell: item => item.target || 'Без привязки' },
  ];
  if (onEdit) columns.push({ key: 'edit', label: 'Действие', cell: item =>
    <Button variant="text" onClick={() => onEdit(item)} aria-label={`Изменить вхождение в строке ${item.row}`}>Изменить</Button> });
  return <DataGrid rows={items} columns={columns} rowKey={item => item.id} density="compact" />;
}

export function MaterialWorkspace({ variant }: { variant: Variant }) {
  const [groups, setGroups] = useState(sampleGroups);
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('');
  const [source, setSource] = useState('');
  const [page, setPage] = useState(0);
  const [selected, setSelected] = useState(variant === 'c' ? '' : sampleGroups[0].id);
  const [editing, setEditing] = useState<{ groupId: string; item?: Occurrence }>();
  const [sourceRow, setSourceRow] = useState<Occurrence>();
  const [message, setMessage] = useState('');
  const [memory, setMemory] = useState<Record<string, string>>({});
  const term = search.trim().toLocaleLowerCase('ru');
  const matching = groups.filter(group =>
    (!status || (status === 'partial'
      ? group.occurrences.some(item => item.target) && group.occurrences.some(item => !item.target)
      : statusOf(group.occurrences) === status))
    && (!source || group.occurrences.some(item => item.source === source))
    && (group.name.toLocaleLowerCase('ru').includes(term) || group.occurrences.some(item => item.code.toLowerCase().includes(term))));
  const shown = matching.slice(page * pageSize, (page + 1) * pageSize);
  const focused = matching.find(group => group.id === selected);
  const editGroup = groups.find(group => group.id === editing?.groupId);

  function assign(groupId: string, itemId: string | undefined, target: string, remember: boolean) {
    const affected = groups.find(group => group.id === groupId)!.occurrences.filter(item => (!itemId || item.id === itemId) && item.target !== target);
    setGroups(previous => previous.map(group => group.id !== groupId ? group : {
      ...group, occurrences: group.occurrences.map(item => !itemId || item.id === itemId ? { ...item, target } : item),
    }));
    if (remember) setMemory(previous => ({ ...previous, [groupId]: target }));
    setEditing(undefined);
    setMessage(`Изменено вхождений: ${affected.length}.${remember ? ' Правило для импорта обновлено.' : ''}`);
  }

  function detail(group: MaterialGroup) {
    const visible = group.occurrences.filter(item => !source || item.source === source);
    return <section className="min-w-0 space-y-3 rounded-lg border border-outline-variant bg-surface p-4" aria-label="Вхождения материала">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h2 className="text-title-medium">{group.name}</h2>
          <p className="text-body-small text-on-surface-variant">
            Показано {visible.length} из {group.occurrences.length} · {quantity(total(group.occurrences), group.unit)} всего
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <GroupStatus occurrences={group.occurrences} />
          <Button variant="filled" onClick={() => setEditing({ groupId: group.id })}>Изменить группу</Button>
        </div>
      </div>
      {memory[group.id] && <p className="text-body-small text-on-surface-variant">Правило для импорта: {memory[group.id]}</p>}
      <Occurrences items={visible} unit={group.unit} onRow={setSourceRow}
        onEdit={item => setEditing({ groupId: group.id, item })} />
    </section>;
  }

  const columns: DataGridColumn<MaterialGroup>[] = [
    { key: 'name', label: 'Материал из сметы', rowHeader: true, wrap: true, cell: group =>
      <Button variant="text" onClick={() => setSelected(variant === 'a' && selected === group.id ? '' : group.id)}
        aria-expanded={variant === 'a' ? selected === group.id : undefined}>
        {group.name}
      </Button> },
    { key: 'quantity', label: 'Всего', cell: group => quantity(total(group.occurrences), group.unit) },
    { key: 'count', label: 'Вхождения', cell: group => group.occurrences.length },
    { key: 'status', label: 'Привязка', cell: group => <GroupStatus occurrences={group.occurrences} /> },
  ];

  const filters = <div className="flex flex-wrap items-center gap-3">
    <div className="min-w-0 flex-1">
      <TextField label="Материал или обоснование" value={search}
        onChange={event => { setSearch(event.currentTarget.value); setPage(0); }} />
    </div>
    <Select variant="chip" aria-label="Состояние привязки" emptyItem="Все состояния"
      value={status} onValueChange={value => { setStatus(value); setPage(0); }}>
      {Object.entries(statusLabels).map(([key, title]) => <SelectItem value={key} key={key}>{title}</SelectItem>)}
    </Select>
    <Select variant="chip" aria-label="Источник" emptyItem="Все источники"
      value={source} onValueChange={value => { setSource(value); setPage(0); }}>
      {Object.entries(sourceLabels).map(([key, title]) => <SelectItem value={key} key={key}>{title}</SelectItem>)}
    </Select>
  </div>;
  const pager = <div className="flex flex-wrap items-center justify-between gap-2">
    <p className="text-body-small text-on-surface-variant">
      {shown.length ? `${page * pageSize + 1}–${page * pageSize + shown.length} из ${matching.length}` : 'Материалы не найдены'}
    </p>
    <div className="flex gap-2">
      <Button variant="text" disabled={page === 0} onClick={() => setPage(page - 1)}>Назад</Button>
      <Button variant="text" disabled={(page + 1) * pageSize >= matching.length} onClick={() => setPage(page + 1)}>Дальше</Button>
    </div>
  </div>;

  return <main className="mx-auto max-w-screen-2xl space-y-4 p-4 text-on-surface md:p-6">
    <PageHeader title="Материалы редакции № 4" subtitle="ЛСР 02-01-03 · Электромонтажные работы"
      actions={<a className="focus-ring text-label-large text-primary" href="./?section=mockups&project=plan-estimate-mapping-04-material-workspace">
        К макетам
      </a>} />
    <nav aria-label="Варианты компоновки" className="flex flex-wrap gap-2">
      {Object.entries(variants).map(([key, title]) => <a key={key} href={`?page=${key}`}
        aria-current={key === variant ? 'page' : undefined}
        className={`focus-ring rounded-full px-3 py-2 text-label-large ${key === variant ? 'bg-secondary-container text-on-secondary-container' : 'text-primary'}`}>{title}</a>)}
    </nav>
    {message && <p role="status" className="text-body-medium text-on-surface-variant">{message}</p>}
    {variant === 'c' && focused ? <>
      <Button variant="text" onClick={() => setSelected('')}>К списку материалов</Button>
      <p className="text-label-medium text-on-surface-variant">Шаг 2 из 3 · Проверить вхождения</p>
      {detail(focused)}
    </> : <>
      {variant === 'c' && <p className="text-label-medium text-on-surface-variant">Шаг 1 из 3 · Выбрать материал</p>}
      {filters}
      {variant === 'b' ? <div className="grid items-start gap-4 lg:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
        <div className="min-w-0 space-y-2">
          {shown.map(group => <div key={group.id} className={`rounded-lg border border-outline-variant p-2 ${group.id === selected ? 'bg-secondary-container' : 'bg-surface'}`}>
            <Button variant="text" onClick={() => setSelected(group.id)} aria-pressed={group.id === selected}>{group.name}</Button>
            <div className="flex flex-wrap justify-between gap-2 px-2 text-body-small">
              <span>{quantity(total(group.occurrences), group.unit)} · {group.occurrences.length} вх.</span>
              <GroupStatus occurrences={group.occurrences} />
            </div>
          </div>)}
          {pager}
        </div>
        {focused && detail(focused)}
      </div> : variant === 'a' && shown.some(group => group.id === selected) ? <div className="space-y-2">
        <DataGrid rows={shown.slice(0, shown.findIndex(group => group.id === selected) + 1)}
          columns={columns} rowKey={group => group.id} density="compact" />
        {focused && detail(focused)}
        {shown.at(-1)?.id !== selected && <DataGrid rows={shown.slice(shown.findIndex(group => group.id === selected) + 1)}
          columns={columns} rowKey={group => group.id} density="compact" />}
        {pager}
      </div> : <div className="space-y-2">
        <DataGrid rows={shown} columns={columns} rowKey={group => group.id} density="compact" />
        {pager}
      </div>}
    </>}
    {editGroup && editing && <AssignDialog group={editGroup} item={editing.item}
      wizard={variant === 'c'} onClose={() => setEditing(undefined)} onRow={setSourceRow} onAssign={assign} />}
    {sourceRow && <Modal open nothingToLose title={`Строка ЛСР № ${sourceRow.row}`} onOpenChange={open => { if (!open) setSourceRow(undefined); }}>
      <p className="text-body-medium">{sourceRow.section} · {sourceRow.rowName}</p>
      <p className="text-body-small text-on-surface-variant">{sourceLabels[sourceRow.source]} · {sourceRow.code}</p>
    </Modal>}
  </main>;
}

function AssignDialog({ group, item, wizard, onClose, onRow, onAssign }: {
  group: MaterialGroup; item?: Occurrence; wizard: boolean; onClose: () => void;
  onRow: (item: Occurrence) => void; onAssign: (groupId: string, itemId: string | undefined, target: string, remember: boolean) => void;
}) {
  const [scope, setScope] = useState<Scope>(item ? 'occurrence' : 'group');
  const [target, setTarget] = useState('');
  const [remember, setRemember] = useState(false);
  const items = scope === 'occurrence' && item ? [item] : group.occurrences;
  const replaced = items.filter(occurrence => occurrence.target && occurrence.target !== target).length;
  return <Modal open wide={!wizard} fullScreen={wizard}
    title={wizard ? 'Шаг 3 из 3 · Подтвердить привязку' : 'Подтвердить привязку'}
    onOpenChange={open => { if (!open) onClose(); }}
    footer={<><ModalExit /><ModalPrimary disabled={!target}
      onClick={() => onAssign(group.id, scope === 'occurrence' ? item?.id : undefined, target, remember)}>
      Применить
    </ModalPrimary></>}>
    <div className="space-y-4">
      <p className="text-body-medium">{group.name} · {quantity(total(items), group.unit)}</p>
      {item ? <Select label="Охват" value={scope} onValueChange={value => setScope(value === 'group' ? 'group' : 'occurrence')}>
        <SelectItem value="occurrence">Только вхождение в строке № {item.row}</SelectItem>
        <SelectItem value="group">Вся группа, включая скрытые фильтром</SelectItem>
      </Select> : <p className="text-body-medium">Вся группа, включая скрытые фильтром</p>}
      <Select label="Карточка номенклатуры" value={target} onValueChange={setTarget}>
        {catalog.map(name => <SelectItem key={name} value={name}>{name}</SelectItem>)}
      </Select>
      <Checkbox checked={remember} onChange={setRemember} label="Запомнить для будущих импортов" />
      <p className="text-body-medium">Вхождений в охвате: {items.length}. Действующих связей к замене: {replaced}.</p>
      <Occurrences items={items} unit={group.unit} onRow={onRow} />
    </div>
  </Modal>;
}
