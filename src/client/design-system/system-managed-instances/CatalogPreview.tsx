import { newLocalId } from '@/shared/utils/localId';
import { useState } from 'react';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { CountText } from '@/shared/ui/CountText';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { PageHeader } from '@/shared/ui/PageHeader';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { Add, Close, Folder } from '@/shared/ui/icons';
import { RecordDetails, RecordEditor } from './RecordParts';
import { canEdit, initialEntries, newEntry, path, treeName, trees, typeLabels, writableTrees,
  type Category, type RecordEntry, type Role, type Variant } from './model';

const categories: Category[] = ['group', 'test', 'work', 'material'];

export function CatalogPreview({ variant, initialId }: { variant: Variant; initialId: string }) {
  const [entries, setEntries] = useState(initialEntries);
  const [role, setRole] = useState<Role>('editor');
  const [type, setType] = useState('');
  const [tree, setTree] = useState('');
  const [search, setSearch] = useState('');
  const [archived, setArchived] = useState(false);
  const [selectedId, setSelectedId] = useState(initialId);
  const [treePanel, setTreePanel] = useState('');
  const [draft, setDraft] = useState<RecordEntry>();
  const [notice, setNotice] = useState('');
  const selected = entries.find(entry => entry.id === selectedId);
  const eligible = entries.filter(entry => archived || !entry.archived);
  const rows = eligible.filter(entry => (!type || entry.type === type) && (!tree || entry.tree === tree))
    .filter(entry => [typeLabels[entry.type], entry.name, entry.type === 'group' ? treeName(entry.tree) : '', path(entry, entries)]
      .some(value => value.toLocaleLowerCase().includes(search.trim().toLocaleLowerCase())));
  const treeChoices = writableTrees(role);
  const groupCreate = !!treeChoices.length && (!tree || treeChoices.some(choice => choice.id === tree));
  const ordinaryCreate = role === 'editor' && type !== 'group';
  const columns: DataGridColumn<RecordEntry>[] = [
    { key: 'name', label: 'Название', rowHeader: true, wrap: true, cell: row => <div>
      <span>{row.name}</span>
      {row.type === 'group' && <div><StatusText>Управляется системой</StatusText></div>}
      {row.archived && <div><StatusText tone="quiet">В архиве</StatusText></div>}
    </div> },
    { key: 'type', label: 'Тип', cell: row => typeLabels[row.type] },
    { key: 'path', label: 'Дерево и путь', wrap: true, cell: row => row.type === 'group'
      ? <div>{treeName(row.tree)}<div className="text-body-small text-on-surface-variant">{path(row, entries)}</div></div>
      : '—' },
  ];

  function open(id: string) {
    setSelectedId(id);
    setDraft(undefined);
  }

  function save(entry: RecordEntry) {
    const saved = { ...entry, id: entry.id || newLocalId() };
    setEntries(previous => entry.id ? previous.map(item => item.id === entry.id ? saved : item) : [...previous, saved]);
    setDraft(undefined);
    setNotice(entry.id ? 'Изменения сохранены' : 'Запись создана');
    setSelectedId(saved.id);
  }

  const create = <>
    {groupCreate && (!type || type === 'group') && <Button variant={type ? 'filled' : 'tonal'}
      icon={<Icon icon={Add} size={18} />} onClick={() => setDraft(newEntry('group', tree))}>Новая группа</Button>}
    {ordinaryCreate && <Button variant="filled" icon={<Icon icon={Add} size={18} />}
      onClick={() => setDraft(newEntry(type === 'work' || type === 'material' ? type : 'test'))}>Новая запись</Button>}
  </>;
  const filters = <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
    <SearchInput ariaLabel="Поиск записей" placeholder="Название, тип или путь" value={search} onChange={setSearch} />
    <Select label="Тип записи" value={type} emptyItem={'Все записи · ' + eligible.length} onValueChange={value => {
      setType(value);
      setTree('');
    }}>
      {categories.map(category => <SelectItem key={category} value={category}>
        {typeLabels[category]} · {eligible.filter(entry => entry.type === category).length}
      </SelectItem>)}
    </Select>
    {type === 'group' && <Select label="Дерево" value={tree} emptyItem="Все деревья" onValueChange={setTree}>
      {trees.map(choice => <SelectItem key={choice.id} value={choice.id}>{choice.label}</SelectItem>)}
    </Select>}
    <Select label="Состояние" value={archived ? 'all' : 'active'} onValueChange={value => setArchived(value === 'all')}>
      <SelectItem value="active">Действующие</SelectItem><SelectItem value="all">Включая архив</SelectItem>
    </Select>
  </div>;
  const editor = draft && <RecordEditor key={draft.id || draft.type} initial={draft} entries={entries} role={role}
    modal={variant === 'a' || draft.type !== 'group'} onSave={save} onClose={() => setDraft(undefined)} />;
  const detail = selected && <RecordDetails entry={selected} entries={entries} editable={canEdit(role, selected)}
    onEdit={() => setDraft(selected)} onTree={() => setTreePanel(selected.tree)} />;
  const fullPage = variant === 'c' && (selected || draft?.type === 'group');
  const side = variant === 'a' && selected || variant === 'b';

  return <main className="mx-auto max-w-screen-2xl space-y-4 p-4 text-on-surface md:p-6">
    <div className="flex flex-wrap items-end justify-between gap-3">
      <PageHeader className="min-w-56 flex-1" title={treePanel ? treeName(treePanel) : fullPage ? selected?.name ?? 'Создание записи' : 'Общие данные'}
        breadcrumb={treePanel ? 'Данные / Общие данные / Деревья групп' : fullPage ? 'Данные / Общие данные' : 'Данные'}
        actions={!treePanel && !fullPage && create} />
      <div className="w-full sm:w-64">
        <Select label="Права в макете" value={role} onValueChange={value => {
          setRole(value as Role);
          setDraft(undefined);
        }}>
          <SelectItem value="editor">Редактор всех деревьев</SelectItem>
          <SelectItem value="work-editor">Редактор видов работ</SelectItem>
          <SelectItem value="reader">Только чтение</SelectItem>
        </Select>
      </div>
    </div>
    <p role="status" className={notice ? 'text-label-medium text-on-surface-variant' : 'sr-only'}>{notice}</p>

    {treePanel ? <>
      <Button variant="outlined" onClick={() => setTreePanel('')}>Назад в общие данные</Button>
      <Card title="Ветки дерева" variant="outlined" flush>
        {entries.filter(entry => entry.type === 'group' && entry.tree === treePanel)
          .sort((left, right) => path(left, entries).localeCompare(path(right, entries), 'ru'))
          .map(entry => <ListItem
          key={entry.id} passive icon={Folder} headline={entry.name} depth={path(entry, entries).split(' / ').length - 1}
            supporting={path(entry, entries) + (entry.id === selectedId ? ' · Открытая группа' : '')} />)}
      </Card>
    </> : fullPage ? <>
      <Button variant="outlined" onClick={() => open('')}>К списку записей</Button>
      <Card className="max-w-screen-md" variant="outlined">{draft?.type === 'group' ? editor : detail}</Card>
      {draft?.type !== 'group' && editor}
    </> : <>
      {filters}
      <p className="text-label-medium text-on-surface-variant" aria-live="polite">
        <CountText>{rows.length}</CountText> {rows.length === 1 ? 'запись' : rows.length >= 2 && rows.length <= 4 ? 'записи' : 'записей'}
      </p>
      <div className={side ? 'grid items-start gap-4 lg:grid-cols-3' : ''}>
        <section className={side && variant === 'a' ? 'min-w-0 lg:col-span-2' : 'min-w-0'} aria-label="Список общих записей">
          {variant === 'b'
            ? <Card variant="outlined" flush>
              {rows.map(entry => <ListItem key={entry.id} headline={entry.name}
                supporting={entry.type === 'group' ? <>
                  <span>{typeLabels.group} · {treeName(entry.tree)} · {path(entry, entries)}</span>
                  <span className="block"><StatusText>Управляется системой</StatusText></span>
                </> : typeLabels[entry.type]}
                selected={entry.id === selectedId} onClick={() => open(entry.id)} />)}
              {!rows.length && <p className="p-4 text-body-medium text-on-surface-variant">Записи по запросу не найдены.</p>}
            </Card>
            : <DataGrid rows={rows} columns={columns} rowKey={entry => entry.id} state={search || type ? 'filtered-out' : 'no-data'}
                rowOpen={entry => entry.id === selectedId} onRowOpen={entry => open(entry.id)} />}
        </section>

        {variant === 'a' && selected && <Card title={selected.name} variant="outlined"
          menu={<IconButton icon={Close} label="Закрыть карточку" onClick={() => open('')} />}>
          {detail}
        </Card>}
        {variant === 'b' && <Card className="min-w-0 lg:col-span-2" variant="outlined"
          title={!draft && selected ? selected.name : undefined}>
          {draft?.type === 'group' ? editor : detail ?? <p className="text-body-medium text-on-surface-variant">Выберите запись из списка.</p>}
        </Card>}
      </div>
      {(variant === 'a' || draft?.type !== 'group') && editor}
    </>}
  </main>;
}
