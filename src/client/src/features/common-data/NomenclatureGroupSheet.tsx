import { useRef, useState, type ComponentProps } from 'react';
import {
  matchesNomenclaturePath, nomenclaturePath, NO_NOMENCLATURE_GROUP, useArchiveNomenclatureGroup,
  useNomenclatureGroups, useSaveNomenclatureGroup, type NomenclatureGroup,
} from '@/shared/api/nomenclatureGroups';
import { Button, IconButton } from '@/shared/ui/Button';
import { Close, Edit, FilterAlt, Folder, FolderOpen, KeyboardArrowDown, ChevronRight } from '@/shared/ui/icons';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { SearchInput } from '@/shared/ui/SearchInput';
import { SideSheet } from '@/shared/ui/SideSheet';
import { focusFromLayer } from '@/shared/ui/layerFocus';
import { ClassificationGroupEditor } from './ClassificationGroupEditor';
import { apiError } from '@/shared/utils/apiError';

export function NomenclatureGroupSheet({ branch, onPick, canEdit, initialOpen = false, sheetAvailable = true }: {
  branch: string; onPick: (id: string) => void; canEdit: boolean; initialOpen?: boolean; sheetAvailable?: boolean;
}) {
  const [mode, setMode] = useState<'filter' | 'manage' | undefined>(initialOpen ? 'filter' : undefined);
  const [edit, setEdit] = useState<NomenclatureGroup | null>();
  if (!sheetAvailable && mode !== undefined) setMode(undefined);
  const [search, setSearch] = useState('');
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const manageButton = useRef<HTMLButtonElement>(null);
  const groups = useNomenclatureGroups();
  const tree = groups.data ?? [];
  const selected = tree.find(group => group.id === branch);
  const archivedBranch = !!branch && branch !== NO_NOMENCLATURE_GROUP && groups.isSuccess && !selected;

  function choose(id: string) {
    onPick(id);
    setMode(undefined);
  }

  function open(next: 'filter' | 'manage') {
    setSearch('');
    setMode(next);
  }

  function close() {
    setMode(undefined);
    if (mode === 'manage') requestAnimationFrame(() => {
      if (manageButton.current) focusFromLayer(manageButton.current);
    });
  }

  const render = (group: NomenclatureGroup, depth: number) => {
    const children = search.trim() ? [] : tree.filter(item => item.parentId === group.id);
    const isOpen = expanded.has(group.id);
    const path = nomenclaturePath(group);
    return <li key={group.id}>
      <ListItem depth={depth} headline={group.name} icon={isOpen ? FolderOpen : Folder}
        supporting={depth > 0 || search.trim() ? <span className="break-words">{path}</span> : undefined}
        selected={group.id === branch}
        onClick={() => mode === 'manage' ? setEdit(group) : choose(group.id)}
        leadingAction={children.length > 0 ? <IconButton aria-expanded={isOpen}
          label={`${isOpen ? 'Свернуть' : 'Раскрыть'} ${path}`}
          icon={isOpen ? KeyboardArrowDown : ChevronRight}
          onClick={() => setExpanded(current => {
            const next = new Set(current);
            if (next.has(group.id)) next.delete(group.id); else next.add(group.id);
            return next;
          })} /> : undefined}
        action={mode === 'manage' ? <IconButton icon={Edit} label={`Изменить ${path}`}
          onClick={() => setEdit(group)} /> : undefined} />
      {isOpen && children.length > 0 && <ul>{children.map(child => render(child, depth + 1))}</ul>}
    </li>;
  };
  const roots = search.trim() ? tree.filter(group => matchesNomenclaturePath(group, search))
    : tree.filter(group => !group.parentId);

  return <>
    <Button variant="outlined" multiline icon={<Icon icon={FilterAlt} size={18} />}
      aria-expanded={mode === 'filter'} onClick={() => open('filter')}>
      Ветка: {branch === NO_NOMENCLATURE_GROUP ? 'Без группы' : selected ? nomenclaturePath(selected)
        : archivedBranch ? 'Недоступна' : 'Все позиции'}
    </Button>
    {archivedBranch && <IconButton icon={Close} label="Сбросить недоступную ветку" onClick={() => choose('')} />}
    {canEdit && <Button ref={manageButton} variant="tonal" aria-expanded={mode === 'manage' && edit === undefined}
      onClick={() => open('manage')}>Управление группами</Button>}
    <SideSheet variant="modal" open={!!mode && edit === undefined} onClose={close}
      title={mode === 'manage' ? 'Управление группами' : 'Фильтр по ветке'}>
      <div className="space-y-3">
        <SearchInput value={search} onChange={setSearch} ariaLabel="Поиск групп в дереве" placeholder="Название или полный путь" />
        {mode === 'manage' && <Button variant="tonal" onClick={() => setEdit(null)}>Новая группа</Button>}
        <nav aria-label="Дерево локальных групп">
          {mode === 'filter' && <>
            <ListItem headline="Все позиции" selected={!branch} onClick={() => choose('')} />
            <ListItem headline="Без группы" selected={branch === NO_NOMENCLATURE_GROUP} onClick={() => choose(NO_NOMENCLATURE_GROUP)} />
          </>}
          {groups.isPending && <p role="status">Загрузка групп…</p>}
          {groups.isError && <div className="space-y-2">
            <p role="alert" className="text-error">{apiError(groups.error, 'Группы не загрузились')}</p>
            <Button variant="outlined" loading={groups.isFetching} onClick={() => void groups.refetch()}>Повторить чтение</Button>
          </div>}
          {groups.isSuccess && (roots.length > 0 ? <ul>{roots.map(group => render(group, 0))}</ul>
            : <p className="p-3 text-body-medium text-on-surface-variant">
              {search.trim() ? 'Группы по запросу не найдены.' : 'Локальных групп пока нет.'}
            </p>)}
        </nav>
      </div>
    </SideSheet>
    {edit !== undefined && <GroupEditor key={edit?.version ?? 'new'} group={edit} tree={tree} initialParent={selected?.id ?? ''}
      onClose={() => setEdit(undefined)} onArchive={id => { if (id === branch) onPick(''); }}
      onReload={async id => {
        const fresh = await groups.refetch();
        if (fresh.isSuccess) setEdit(fresh.data.find(item => item.id === id));
      }} />}
  </>;
}

function GroupEditor(props: Omit<ComponentProps<typeof ClassificationGroupEditor>, 'save' | 'archive'>) {
  const save = useSaveNomenclatureGroup();
  const archive = useArchiveNomenclatureGroup();
  return <ClassificationGroupEditor {...props} save={save} archive={archive} />;
}
