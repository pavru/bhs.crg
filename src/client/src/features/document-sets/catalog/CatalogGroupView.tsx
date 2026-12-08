import { useNavigate } from 'react-router';
import { classificationTreeUrl } from '@/shared/api/classificationTrees';
import { NOMENCLATURE_DIRECTORY } from '@/shared/api/nomenclatureGroups';
import type { CatalogGroup, CatalogTree } from '@/shared/api/systemCatalog';
import type { CommonDataEntry } from '@/shared/api/types';
import { ArchivedMark } from '@/shared/ui/ArchivedMark';
import { ArchivedRows } from '@/shared/ui/ArchivedRows';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Add, Close, Folder } from '@/shared/ui/icons';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { Menu, MenuItem } from '@/shared/ui/Menu';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { catalogEditor } from './catalogInstanceEditors';

export function GroupCatalogAdd({ ordinary, group, onAdd, onAddGroup }: {
  ordinary: boolean; group: boolean; onAdd: () => void; onAddGroup: () => void;
}) {
  if (!ordinary && !group) return null;
  const trigger = <Button variant="filled" icon={<Icon icon={Add} size={18} />}>Добавить запись</Button>;
  return group ? <Menu trigger={trigger} align="end">
    {ordinary && <MenuItem onSelect={onAdd}>Обычная запись</MenuItem>}
    <MenuItem onSelect={onAddGroup}>Новая группа</MenuItem>
  </Menu> : <Button variant="filled" icon={<Icon icon={Add} size={18} />} onClick={onAdd}>Добавить запись</Button>;
}

export function CatalogGroupTreeFilter({ trees, tree, onChange }: {
  trees: CatalogTree[]; tree: string; onChange: (tree: string) => void;
}) {
  return <Select label="Дерево" emptyItem="Все деревья" value={tree} onValueChange={onChange}>
    {trees.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}
  </Select>;
}

export function CatalogGroupRows({ entries, groups, selectedId, onSelect, searching, table }:  {
  entries: CommonDataEntry[]; groups: ReadonlyMap<string, CatalogGroup>; selectedId?: string;
  onSelect: (entry: CommonDataEntry) => void; searching: boolean; table: boolean;
}) {
  const live = entries.filter(entry => !entry.archived);
  const archived = entries.filter(entry => entry.archived);
  const row = (entry: CommonDataEntry) => {
    const group = groups.get(entry.id);
    return <ListItem key={entry.id} icon={Folder}
      headline={entry.displayName} selected={entry.id === selectedId} onClick={() => onSelect(entry)}
      supporting={group && <span className="break-words">{group.treeLabel} · {group.path.join(' / ')}</span>}
      trailing={entry.archived ? <ArchivedMark /> : <StatusText>Управляется системой</StatusText>} />;
  };
  const columns: DataGridColumn<CommonDataEntry>[] = [
    { key: 'name', label: 'Название', rowHeader: true, wrap: true, cell: entry => <div>
      <span>{entry.displayName}</span>
      <div><StatusText>Управляется системой</StatusText></div>
      {entry.archived && <ArchivedMark />}
    </div> },
    { key: 'path', label: 'Дерево и путь', wrap: true, cell: entry => {
      const group = groups.get(entry.id);
      return group ? <div>{group.treeLabel}
        <div className="text-body-small text-on-surface-variant">{group.path.join(' / ')}</div>
      </div> : '—';
    } },
  ];
  const render = (items: CommonDataEntry[]) => table && items.length > 0
    ? <DataGrid framed={false} rows={items} columns={columns} rowKey={entry => entry.id}
      rowOpen={entry => entry.id === selectedId} onRowOpen={onSelect} />
    : <div className="divide-y divide-surface-container">{items.map(row)}</div>;
  return <>
    {render(live)}
    {!live.length && <p className="px-4 py-3 text-body-medium text-on-surface-variant">Действующих записей нет.</p>}
    <ArchivedRows count={archived.length} forceOpen={searching || archived.some(entry => entry.id === selectedId)}>
      {render(archived)}
    </ArchivedRows>
  </>;
}

export function CatalogGroupCard({ entry, group, workTypeId, onEdit, onClose }: {
  entry: CommonDataEntry; group?: CatalogGroup; workTypeId?: string;
  onEdit: () => void; onClose: () => void;
}) {
  const navigate = useNavigate();
  const to = group && !entry.archived && groupTreeLink(group, workTypeId);
  return <Card className="space-y-4" title={<span className="break-words">{entry.displayName}</span>}
    menu={<IconButton icon={Close} label="Закрыть карточку" onClick={onClose} />}>
    <div className="flex flex-wrap gap-2">
      <StatusText tone="primary">Управляется системой</StatusText>
      {entry.archived && <ArchivedMark />}
    </div>
    {group && <dl className="space-y-3 break-words text-body-medium">
      <div><dt className="text-on-surface-variant">Дерево</dt><dd>{group.treeLabel}</dd></div>
      <div><dt className="text-on-surface-variant">Родитель</dt>
        <dd>{group.parentName ?? (group.parentId ? 'Недоступен' : 'Корневая группа')}</dd></div>
      <div><dt className="text-on-surface-variant">Полный путь</dt><dd>{group.path.join(' / ')}</dd></div>
    </dl>}
    <div className="flex flex-wrap gap-2">
      {catalogEditor(group?.editEditor) === 'group' && <Button variant="filled" onClick={onEdit}>Изменить</Button>}
      {to && <Button variant="outlined" onClick={() => void navigate(to)}>Открыть в дереве</Button>}
    </div>
  </Card>;
}

function groupTreeLink(group: CatalogGroup, workTypeId?: string) {
  if (group.tree === 'nomenclature' || group.tree === 'work-type') {
    const type = group.tree === 'nomenclature' ? NOMENCLATURE_DIRECTORY : workTypeId ?? '__work-type__';
    return `/common-data?${new URLSearchParams({ type, branch: group.id, treePanel: '1' })}`;
  }
  return classificationTreeUrl(group.tree, group.id);
}
