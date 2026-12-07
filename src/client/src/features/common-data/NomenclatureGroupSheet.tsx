import { useId, useRef, useState } from 'react';
import {
  matchesNomenclaturePath, nomenclaturePath, NO_NOMENCLATURE_GROUP, useArchiveNomenclatureGroup,
  useNomenclatureGroups, useSaveNomenclatureGroup, type NomenclatureGroup,
} from '@/shared/api/nomenclatureGroups';
import { Button, IconButton } from '@/shared/ui/Button';
import { Close, Edit, FilterAlt, Folder, FolderOpen, KeyboardArrowDown, ChevronRight } from '@/shared/ui/icons';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { SideSheet } from '@/shared/ui/SideSheet';
import { TextField } from '@/shared/ui/TextField';
import { focusFromLayer } from '@/shared/ui/layerFocus';
import { apiError } from '@/shared/utils/apiError';

export function NomenclatureGroupSheet({ branch, onPick, canEdit }: {
  branch: string; onPick: (id: string) => void; canEdit: boolean;
}) {
  const [mode, setMode] = useState<'filter' | 'manage'>();
  const [edit, setEdit] = useState<NomenclatureGroup | null>();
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

function GroupEditor({ group, tree, initialParent, onClose, onArchive, onReload }: {
  group: NomenclatureGroup | null; tree: NomenclatureGroup[]; initialParent: string;
  onClose: () => void; onArchive: (id: string) => void; onReload: (id: string) => Promise<void>;
}) {
  const formId = useId();
  const originalName = group?.name ?? '';
  const originalParent = group ? group.parentId ?? '' : initialParent;
  const [name, setName] = useState(originalName);
  const [parent, setParent] = useState(originalParent);
  const [confirm, setConfirm] = useState(false);
  const save = useSaveNomenclatureGroup();
  const archive = useArchiveNomenclatureGroup();
  const stale = ((save.error ?? archive.error) as { response?: { data?: { code?: string } } } | undefined)
    ?.response?.data?.code === 'stale-group';
  const refusal = (archive.error as { response?: { data?: {
    children?: { name: string }[];
    positions?: { name: string | null; archived: boolean }[];
  } } } | undefined)?.response?.data;
  const children = new Set(group ? [group.id] : []);
  for (const item of tree) if (item.parentId && children.has(item.parentId)) children.add(item.id);
  const busy = save.isPending || archive.isPending;
  const canSave = !!name.trim() && !stale && !busy;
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
      <Select label="Родитель" emptyItem="Корневая группа" value={parent} onValueChange={setParent}>
        {tree.filter(item => !children.has(item.id)).map(item =>
          <SelectItem key={item.id} value={item.id}>{nomenclaturePath(item)}</SelectItem>)}
      </Select>
      {group && <Button danger disabled={busy || stale} onClick={() => setConfirm(true)}>Архивировать</Button>}
      {group && confirm && <div className="space-y-2 border-y border-outline-variant py-3">
        <p className="text-body-medium">Архивировать «{group.name}»?</p>
        <Button danger variant="outlined" disabled={save.isPending} loading={archive.isPending} onClick={() => archive.mutate(group, {
          onSuccess: () => { onArchive(group.id); onClose(); },
          onError: () => setConfirm(false),
        })}>Подтвердить архивирование</Button>
        <Button onClick={() => setConfirm(false)} disabled={archive.isPending}>Отмена архива</Button>
      </div>}
      {(save.isError || archive.isError) && <div role="alert" className="space-y-1 text-body-medium text-error">
        <p>{apiError(save.error ?? archive.error, 'Не удалось сохранить изменение группы')}</p>
        {!!refusal?.children?.length && <p>Подгруппы: {refusal.children.map(x => x.name).join(', ')}</p>}
        {!!refusal?.positions?.length && <p>Позиции: {refusal.positions.map(x =>
          `${x.name ?? 'Без названия'}${x.archived ? ' (в архиве)' : ''}`).join(', ')}</p>}
        {stale && group && <Button variant="outlined" onClick={() => void onReload(group.id)}>Перечитать группу</Button>}
      </div>}
    </form>
  </Modal>;
}
