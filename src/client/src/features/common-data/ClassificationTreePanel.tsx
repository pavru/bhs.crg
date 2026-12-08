import { useRef, useState, type ComponentProps } from 'react';
import {
  classificationGroupPath, matchesClassificationPath, useArchiveClassificationGroup, useClassificationGroups,
  useSaveClassificationGroup, type ClassificationGroup,
} from '@/shared/api/classificationTrees';
import { Button, IconButton } from '@/shared/ui/Button';
import { ChevronRight, Edit, Folder, FolderOpen, KeyboardArrowDown } from '@/shared/ui/icons';
import { focusFromLayer } from '@/shared/ui/layerFocus';
import { ListItem } from '@/shared/ui/ListItem';
import { SearchInput } from '@/shared/ui/SearchInput';
import { apiError } from '@/shared/utils/apiError';
import { ClassificationGroupEditor } from './ClassificationGroupEditor';

export function ClassificationTreePanel({ code, canEdit, initialBranch = '' }: {
  code: string; canEdit: boolean; initialBranch?: string;
}) {
  const groups = useClassificationGroups(code);
  const tree = groups.data ?? [];
  const [search, setSearch] = useState('');
  const [selectedId, setSelectedId] = useState(initialBranch);
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const [edit, setEdit] = useState<ClassificationGroup | null>();
  const opener = useRef<HTMLElement | null>(null);
  const create = useRef<HTMLButtonElement>(null);
  const selected = tree.find(group => group.id === selectedId);
  const initiallyExpanded = new Set<string>();
  if (initialBranch) {
    const parents = new Map(tree.map(group => [group.id, group.parentId]));
    for (let parent = parents.get(initialBranch); parent && !initiallyExpanded.has(parent); parent = parents.get(parent))
      initiallyExpanded.add(parent);
  }
  const searching = !!search.trim();
  const byParent = new Map<string | null, ClassificationGroup[]>();
  for (const group of tree) {
    const siblings = byParent.get(group.parentId);
    if (siblings) siblings.push(group); else byParent.set(group.parentId, [group]);
  }
  const roots = searching ? tree.filter(group => matchesClassificationPath(group, search)) : byParent.get(null) ?? [];

  function openEditor(group: ClassificationGroup | null) {
    opener.current = document.activeElement as HTMLElement | null;
    setEdit(group);
  }

  function closeEditor() {
    setEdit(undefined);
    requestAnimationFrame(() => {
      const target = opener.current?.isConnected ? opener.current : create.current;
      if (target) focusFromLayer(target);
    });
  }

  function branch(group: ClassificationGroup, depth: number) {
    const children = searching ? [] : byParent.get(group.id) ?? [];
    const path = classificationGroupPath(group);
    const open = expanded.has(group.id) !== initiallyExpanded.has(group.id);
    return <li key={group.id}>
      <ListItem depth={depth} headline={group.name} icon={open && children.length ? FolderOpen : Folder}
        supporting={depth > 0 || searching ? <span className="break-words">{path}</span> : undefined}
        selected={selectedId === group.id} onClick={() => setSelectedId(group.id)}
        leadingAction={children.length > 0 && <IconButton
          label={`${open ? 'Свернуть' : 'Раскрыть'} ${path}`} icon={open ? KeyboardArrowDown : ChevronRight}
          aria-expanded={open} onClick={() => setExpanded(current => {
            const next = new Set(current);
            if (next.has(group.id)) next.delete(group.id); else next.add(group.id);
            return next;
          })} />}
        action={canEdit && <IconButton icon={Edit} label={`Изменить группу ${path}`} onClick={() => openEditor(group)} />} />
      {open && children.length > 0 && <ul>{children.map(child => branch(child, depth + 1))}</ul>}
    </li>;
  }

  return <div className="space-y-3">
    <p className="text-body-medium text-on-surface-variant">Подключение к карточкам будет доступно позже.</p>
    {!canEdit && <p className="text-body-medium text-on-surface-variant">Только чтение</p>}
    {groups.isPending && <p role="status">Загрузка групп…</p>}
    {groups.isError && <div className="space-y-2">
      <p role="alert" className="text-error">{apiError(groups.error, 'Группы не загрузились')}</p>
      <Button variant="outlined" loading={groups.isFetching} onClick={() => void groups.refetch()}>Повторить чтение</Button>
    </div>}
    {groups.isSuccess && <>
      <SearchInput ariaLabel="Поиск групп в дереве" placeholder="Название или полный путь" value={search} onChange={setSearch} />
      {canEdit && <Button variant="tonal" ref={create} onClick={() => openEditor(null)}>Новая группа</Button>}
      <nav aria-label="Группы выбранного дерева">
        {roots.length ? <ul>{roots.map(group => branch(group, 0))}</ul> : <p className="text-body-medium">
          {searching ? 'Группы по запросу не найдены.' : 'В дереве пока нет групп.'}
        </p>}
      </nav>
    </>}
    {canEdit && edit !== undefined && <CustomGroupEditor key={edit?.version ?? 'new'} code={code}
      group={edit} tree={tree} initialParent={selected?.id ?? ''} onClose={closeEditor}
      onArchive={id => { if (id === selectedId) setSelectedId(''); }}
      onReload={async id => {
        const fresh = await groups.refetch();
        if (fresh.isSuccess) {
          const latest = fresh.data.find(item => item.id === id);
          if (latest) setEdit(latest); else closeEditor();
        }
      }} />}
  </div>;
}

function CustomGroupEditor({ code, ...props }: Omit<ComponentProps<typeof ClassificationGroupEditor>, 'save' | 'archive'> & { code: string }) {
  const save = useSaveClassificationGroup(code);
  const archive = useArchiveClassificationGroup(code);
  return <ClassificationGroupEditor {...props} save={save} archive={archive} />;
}
