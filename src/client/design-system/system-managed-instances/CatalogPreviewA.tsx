import { newLocalId } from '@/shared/utils/localId';
import { useEffect, useState } from 'react';
import { useLocation, useNavigate } from 'react-router';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { CountText } from '@/shared/ui/CountText';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { Menu, MenuItem } from '@/shared/ui/Menu';
import { PageHeader } from '@/shared/ui/PageHeader';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { Add, Close, Database, KeyboardArrowDown, Folder, Layers } from '@/shared/ui/icons';
import { CatalogShellA } from './CatalogShellA';
import { RecordDetails, RecordEditor } from './RecordParts';
import { canEdit, initialEntries, newEntry, path, treeName, trees, typeLabels, writableTrees,
  type Category, type RecordEntry, type Role } from './model';

const catalogPath = '/common-data';
const treesPath = catalogPath + '/classification-trees';
const onecPath = catalogPath + '/onec-nomenclature';
const categories: Category[] = ['material', 'group', 'test', 'work'];
const codes: Record<Category, string> = {
  material: 'Номенклатура', group: 'ГруппаКлассификации', test: 'ГруппаТестов', work: 'ВидРаботы',
};

export function CatalogPreviewA({ initialId }: { initialId: string }) {
  const { pathname, search: routeQuery } = useLocation();
  const navigate = useNavigate();
  useEffect(() => {
    if (pathname === '/') void navigate(catalogPath, { replace: true });
  }, [navigate, pathname]);

  const [entries, setEntries] = useState(initialEntries);
  const [role, setRole] = useState<Role>('editor');
  const [type, setType] = useState<Category | ''>(() => initialEntries.find(entry => entry.id === initialId)?.type ?? 'group');
  const [tree, setTree] = useState('');
  const [search, setSearch] = useState('');
  const [showArchived, setShowArchived] = useState(false);
  const [selectedId, setSelectedId] = useState(initialId || 'route');
  const [expanded, setExpanded] = useState<Category[]>([]);
  const [draft, setDraft] = useState<RecordEntry>();
  const [notice, setNotice] = useState('');
  const selected = entries.find(entry => entry.id === selectedId);
  const inCatalog = pathname === catalogPath || pathname === '/';
  const inTree = pathname === treesPath;
  const branch = new URLSearchParams(routeQuery).get('tree') ?? '';
  const query = search.trim().toLocaleLowerCase();
  const available = entries.filter(entry => showArchived || !entry.archived);
  const filtered = available.filter(entry => (!type || entry.type === type) && (!tree || entry.tree === tree))
    .filter(entry => [typeLabels[entry.type], entry.name, entry.type === 'group' ? treeName(entry.tree) : '', path(entry, entries)]
      .some(value => value.toLocaleLowerCase().includes(query)));
  const canCreateGroup = writableTrees(role).some(choice => !tree || choice.id === tree) && (!type || type === 'group');
  const canCreateOrdinary = role === 'editor' && type !== 'group';
  const count = (category: Category | '') => entries.filter(entry => !entry.archived && (!category || entry.type === category)).length;
  const columns: DataGridColumn<RecordEntry>[] = [
    { key: 'name', label: 'Название', rowHeader: true, wrap: true, cell: row => <div>
      <span>{row.name}</span>
      {row.type === 'group' && <div><StatusText>Управляется системой</StatusText></div>}
      {row.archived && <div><StatusText tone="quiet">В архиве</StatusText></div>}
    </div> },
    { key: 'path', label: 'Дерево и путь', wrap: true, cell: row => row.type === 'group'
      ? <div>{treeName(row.tree)}<div className="text-body-small text-on-surface-variant">{path(row, entries)}</div></div>
      : row.note ?? '—' },
  ];

  function selectType(category: Category | '') {
    setType(category);
    setTree('');
    setSelectedId('');
  }

  function save(entry: RecordEntry) {
    const saved = { ...entry, id: entry.id || newLocalId() };
    setEntries(previous => entry.id ? previous.map(item => item.id === entry.id ? saved : item) : [...previous, saved]);
    setDraft(undefined);
    setNotice(entry.id ? 'Изменения сохранены' : 'Запись создана');
    setSelectedId(saved.id);
  }

  function openTree(id: string) {
    void navigate(id ? treesPath + '?tree=' + encodeURIComponent(id) : treesPath);
  }

  function table(rows: RecordEntry[]) {
    return <DataGrid framed={false} rows={rows} columns={columns} rowKey={entry => entry.id}
      rowOpen={entry => entry.id === selectedId} onRowOpen={entry => setSelectedId(entry.id)} />;
  }

  const create = (canCreateGroup || canCreateOrdinary) && <Menu trigger={<Button variant="filled"
    icon={<Icon icon={Add} size={18} />}>Добавить запись</Button>}>
    {canCreateGroup && <MenuItem icon={Folder} onSelect={() => setDraft(newEntry('group', tree))}>Новая группа</MenuItem>}
    {canCreateOrdinary && <MenuItem icon={Database}
      onSelect={() => setDraft(newEntry(type === 'work' || type === 'material' ? type : 'test'))}>Новая запись</MenuItem>}
  </Menu>;

  const card = selected && <Card title={selected.name} variant="outlined"
    menu={<IconButton icon={Close} label="Закрыть карточку" onClick={() => setSelectedId('')} />}>
    <RecordDetails entry={selected} entries={entries} editable={canEdit(role, selected)}
      onEdit={() => setDraft(selected)} onTree={() => openTree(selected.tree)} />
  </Card>;

  return <CatalogShellA><div className="@container/catalog space-y-4 p-4 md:px-6">
    {inCatalog ? <>
      <PageHeader title="Системный каталог" subtitle="Общие данные, доступные во всех проектах (приоритет 5)"
        actions={<>
          <Button variant="outlined" onClick={() => openTree('')}>Деревья групп</Button>
          <Button variant="tonal" onClick={() => void navigate(onecPath)}>Сопоставление с 1С</Button>
        </>} />
      <div className="flex flex-col items-stretch gap-5 @min-[38rem]/catalog:flex-row @min-[38rem]/catalog:items-start">
        <aside aria-label="Типы каталога" className="hidden w-48 shrink-0 @min-[38rem]/catalog:block">
          {(['', ...categories] as const).map(category => <ListItem key={category}
            headline={category ? typeLabels[category] : 'Все записи'}
            icon={category ? Database : Layers} selected={type === category}
            trailing={<CountText onContainer={type === category ? 'secondary' : false}>{count(category)}</CountText>}
            onClick={() => selectType(category)} />)}
        </aside>
        <section className="@container/records min-w-0 flex-1 space-y-3" aria-label="Записи системного каталога">
          <div className="@min-[38rem]/catalog:hidden">
            <Select label="Тип записи" value={type} emptyItem={'Все записи · ' + count('')}
              onValueChange={value => selectType(value as Category | '')}>
              {categories.map(category => <SelectItem key={category} value={category}>
                {typeLabels[category]} · {count(category)}
              </SelectItem>)}
            </Select>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <div className="min-w-52 max-w-sm flex-1">
              <SearchInput ariaLabel="Поиск записей" value={search} onChange={setSearch}
                placeholder={type ? 'Поиск: ' + typeLabels[type] + '…' : 'Поиск по каталогу…'} />
            </div>
            <span className="flex-1" />
            {create}
          </div>
          {type === 'group' && <div className="flex flex-wrap gap-3">
            <div className="w-full sm:w-50">
              <Select label="Дерево" value={tree} emptyItem="Все деревья" onValueChange={setTree}>
                {trees.map(choice => <SelectItem key={choice.id} value={choice.id}>{choice.label}</SelectItem>)}
              </Select>
            </div>
            <div className="w-full sm:w-48">
              <Select label="Состояние" value={showArchived ? 'all' : 'active'} onValueChange={value => setShowArchived(value === 'all')}>
                <SelectItem value="active">Действующие</SelectItem><SelectItem value="all">Включая архив</SelectItem>
              </Select>
            </div>
          </div>}
          {notice && <p role="status" className="text-body-small text-on-surface-variant">{notice}</p>}
          <div className={card ? 'grid items-start gap-4 @min-[39rem]/records:grid-cols-[minmax(0,1fr)_17rem]' : 'grid gap-3'}>
            <div className="min-w-0 space-y-2">
              {!filtered.length
                ? <p className="p-5 text-body-medium text-on-surface-variant">Ничего не найдено</p>
                : type
                  ? <div className="overflow-hidden rounded-lg border border-outline-variant">
                    <div className="flex items-center justify-between border-b border-outline-variant px-4 py-3">
                      <h2 className="text-title-small">{typeLabels[type]}</h2><CountText>{filtered.filter(entry => !entry.archived).length}</CountText>
                    </div>
                    {table(filtered)}
                  </div>
                  : categories.map(category => {
                    const rows = filtered.filter(entry => entry.type === category);
                    if (!rows.length) return null;
                    const open = !!query || expanded.includes(category);
                    return <div key={category} className="overflow-hidden rounded-lg border border-outline-variant">
                      <button type="button" aria-expanded={open} onClick={() => setExpanded(current => current.includes(category)
                        ? current.filter(item => item !== category) : [...current, category])}
                        className="flex w-full items-center gap-2 px-4 py-3 text-left text-body-medium state-layer focus-ring">
                        <Icon icon={KeyboardArrowDown} size={18} className={open ? 'rotate-180' : ''} />
                        <span className="flex-1">{typeLabels[category]}</span>
                        <code className="hidden text-body-small text-on-surface-variant sm:inline">{codes[category]}</code>
                        <CountText>{rows.filter(entry => !entry.archived).length}</CountText>
                      </button>
                      {open && <div className="border-t border-outline-variant">{table(rows)}</div>}
                    </div>;
                  })}
            </div>
            {card}
          </div>
        </section>
      </div>
    </> : <>
      <PageHeader title={inTree ? branch ? treeName(branch) : 'Деревья групп' : pathname === onecPath ? 'Сопоставление с 1С' : 'Данные'}
        actions={<Button variant="outlined" onClick={() => void navigate(catalogPath)}>Назад в общие данные</Button>} />
      {inTree && <Card title={branch ? 'Ветки дерева' : 'Деревья'} variant="outlined" flush>
        {branch ? entries.filter(entry => entry.type === 'group' && entry.tree === branch && !entry.archived)
          .sort((left, right) => path(left, entries).localeCompare(path(right, entries), 'ru')).map(entry =>
            <ListItem key={entry.id} passive icon={Folder} headline={entry.name}
              depth={path(entry, entries).split(' / ').length - 1} supporting={path(entry, entries)} />)
          : trees.map(choice => <ListItem key={choice.id} headline={choice.label} icon={Folder} onClick={() => openTree(choice.id)} />)}
      </Card>}
    </>}
    <div className="w-full max-w-64 pt-2">
      <Select label="Права в макете" value={role} onValueChange={value => {
        setRole(value as Role);
        setDraft(undefined);
      }}>
        <SelectItem value="editor">Редактор всех деревьев</SelectItem>
        <SelectItem value="work-editor">Редактор видов работ</SelectItem>
        <SelectItem value="reader">Только чтение</SelectItem>
      </Select>
    </div>
    {draft && <RecordEditor key={draft.id || draft.type} initial={draft} entries={entries} role={role} modal
      onSave={save} onClose={() => setDraft(undefined)} />}
  </div></CatalogShellA>;
}
