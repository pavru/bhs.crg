import { useRef, useState } from 'react';
import { useMedia } from '@/shared/hooks/useMedia';
import { Button } from '@/shared/ui/Button';
import { Icon } from '@/shared/ui/Icon';
import { ListItem, LIST_CONTAINER } from '@/shared/ui/ListItem';
import { PageHeader } from '@/shared/ui/PageHeader';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { SideSheet } from '@/shared/ui/SideSheet';
import { ArrowBack, FilterAlt, Folder, FolderCopy, Package2 } from '@/shared/ui/icons';
import { newLocalId } from '@/shared/utils/localId';
import { AssignmentPicker } from './AssignmentPicker';
import { GroupEditor, GroupTree } from './GroupTree';
import { groupPath, initialGroups, initialPositions, matches, restriction, within,
  type Group, type Position, type Variant } from './model';

type Scenario = 'standard' | 'empty' | 'readonly' | 'archived' | 'outside';
const scenarios: Record<Scenario, string> = {
  standard: 'Обычная работа',
  empty: 'Пустая классификация',
  readonly: 'Только чтение',
  archived: 'Позиция в архиве',
  outside: 'Тип вне семейства',
};
const surface = 'min-w-0 overflow-hidden rounded-lg border border-outline-variant bg-surface';
const panelHeading = 'border-b border-outline-variant px-4 py-3 text-title-medium';

export function NomenclatureMockup({ variant }: { variant: Variant }) {
  const [scenario, setScenario] = useState<Scenario>('standard');
  return <main className="mx-auto max-w-screen-2xl space-y-4 p-4 text-on-surface md:p-6">
    <div className="flex flex-wrap items-end justify-between gap-3">
      <PageHeader className="min-w-56 flex-1" title="Номенклатура" subtitle="Общие данные · Системный каталог" />
      <div className="w-full sm:w-56">
        <Select label="Сценарий макета" value={scenario} onValueChange={value => setScenario(value as Scenario)}>
          {Object.entries(scenarios).map(([id, label]) => <SelectItem key={id} value={id}>{label}</SelectItem>)}
        </Select>
      </div>
    </div>
    <Workspace key={scenario} variant={variant} scenario={scenario} />
  </main>;
}

function Workspace({ variant, scenario }: { variant: Variant; scenario: Scenario }) {
  const [groups, setGroups] = useState<Group[]>(() => scenario === 'empty' ? [] : initialGroups);
  const [positions, setPositions] = useState<Position[]>(() => initialPositions
    .map(row => scenario === 'empty' ? { ...row, groups: [] } : row));
  const [branch, setBranch] = useState('');
  const [query, setQuery] = useState('');
  const [selectedId, setSelectedId] = useState(scenario === 'archived' ? 'holder' : scenario === 'outside' ? 'mount' : 'clamp');
  const [panel, setPanel] = useState<'filter' | 'manage'>();
  const [editing, setEditing] = useState<Group>();
  const [assigning, setAssigning] = useState(false);
  const [status, setStatus] = useState('');
  const wide = useMedia('(min-width: 1024px)');
  const cardRef = useRef<HTMLElement>(null);
  const listRef = useRef<HTMLElement>(null);
  const manageButton = useRef<HTMLButtonElement>(null);
  const stepHeading = useRef<HTMLHeadingElement>(null);
  const assignButton = useRef<HTMLButtonElement>(null);
  const readonly = scenario === 'readonly';
  const dedicatedManager = variant === 'c' && panel === 'manage';
  const treeStep = variant === 'b' && !wide && panel === 'filter';
  const shown = positions.filter(row => (!row.status || row.status === scenario)
    && matches(`${row.name} ${row.article}`, query)
    && (!branch || (branch === 'ungrouped' ? row.groups.length === 0 : row.groups.some(id => within(groups, id, branch)))));
  const row = shown.find(item => item.id === selectedId) ?? shown[0];
  const path = (id: string) => groupPath(groups, id);
  const branchName = branch === 'ungrouped' ? 'Без группы' : branch ? path(branch) : 'Все позиции';

  function chooseBranch(id: string) {
    if (dedicatedManager || panel === 'manage') {
      setEditing(groups.find(group => group.id === id));
      return;
    }
    setBranch(id);
    setAssigning(false);
    setPanel(undefined);
    if (treeStep) requestAnimationFrame(() => manageButton.current?.focus());
  }

  function saveGroup(input: Group) {
    const saved = input.id ? input : { ...input, id: newLocalId() };
    setGroups(current => input.id ? current.map(item => item.id === saved.id ? saved : item) : [...current, saved]);
    setEditing(dedicatedManager ? saved : undefined);
    setStatus(input.id ? 'Изменения группы сохранены.' : 'Группа создана.');
  }

  function archiveGroup(id: string) {
    setGroups(current => current.filter(group => group.id !== id));
    if (branch === id) setBranch('');
    setEditing(undefined);
    setStatus('Группа отправлена в архив.');
  }

  function closePanel() {
    setPanel(undefined);
    setEditing(undefined);
    if (dedicatedManager || treeStep) requestAnimationFrame(() => manageButton.current?.focus());
  }

  function closePicker() {
    setAssigning(false);
    if (variant === 'b') requestAnimationFrame(() => (assignButton.current ?? cardRef.current ?? listRef.current)?.focus());
  }

  function tree(mode: 'filter' | 'manage', edit = false) {
    return <GroupTree groups={groups} mode={mode} selected={mode === 'manage' ? editing?.id ?? '' : branch}
      onChoose={chooseBranch} onEdit={edit && !readonly ? setEditing : undefined}
      onCreate={(mode === 'manage' || edit) && !readonly ? () => setEditing({ id: '', name: '', parent: '' }) : undefined} />;
  }

  function editor(group: Group, inDialog: boolean) {
    return <GroupEditor key={`${group.id}/${group.parent}/${group.name}`} group={group} groups={groups} rows={positions} inDialog={inDialog}
      onCancel={() => setEditing(undefined)} onSave={saveGroup} onArchive={() => archiveGroup(group.id)} />;
  }

  const feedback = <p role="status" className={status ? 'text-body-medium text-on-surface-variant' : 'sr-only'}>{status}</p>;

  if (dedicatedManager) return <div className="space-y-4">
    <Button icon={<Icon icon={ArrowBack} size={18} />} onClick={closePanel}>К номенклатуре</Button>
    <h2 className="text-title-large" ref={stepHeading} tabIndex={-1}>Управление группами</h2>
    {feedback}
    <div className="grid items-start gap-4 md:grid-cols-2">
      <section className={surface} aria-label="Группы номенклатуры">
        <h2 className={panelHeading}>Дерево групп</h2>
        <div className="p-3">{tree('manage')}</div>
      </section>
      <section className={surface} aria-label="Карточка группы">
        <h2 className={panelHeading}>{editing?.id ? editing.name : editing ? 'Новая группа' : 'Карточка группы'}</h2>
        <div className="p-4">{editing ? editor(editing, false)
          : <p className="text-body-medium text-on-surface-variant">Выберите группу в дереве.</p>}</div>
      </section>
    </div>
  </div>;

  if (treeStep) return <div className="space-y-4">
    <Button icon={<Icon icon={ArrowBack} size={18} />} onClick={closePanel}>К номенклатуре</Button>
    {feedback}
    <section className={surface}>
      <h2 className={panelHeading} ref={stepHeading} tabIndex={-1}>Локальные группы</h2>
      <div className="p-3">{tree('filter', true)}</div>
    </section>
    {editing && editor(editing, true)}
  </div>;

  return <div className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-3 border-y border-outline-variant py-3">
      <div className="flex min-w-0 flex-wrap items-center gap-2">
        {variant === 'c' ? <div className="min-w-0 max-w-full sm:w-88">
          <Select label="Отбор по ветке" emptyItem="Все позиции" value={branch} onValueChange={chooseBranch}
            hint={branch && branch !== 'ungrouped' ? branchName : undefined}>
            <SelectItem value="ungrouped">Без группы</SelectItem>
            {groups.map(group => <SelectItem key={group.id} value={group.id}>{path(group.id)}</SelectItem>)}
          </Select>
        </div> : variant === 'a' || !wide ?
          <Button ref={manageButton} variant="outlined" icon={<Icon icon={FilterAlt} size={18} />} multiline
            onClick={() => {
              setPanel('filter');
              if (variant === 'b') requestAnimationFrame(() => stepHeading.current?.focus());
            }}>Ветка: {branchName}</Button> :
          <span className="break-words text-body-medium text-on-surface-variant">Ветка: {branchName}</span>}
      </div>
      {variant !== 'b' && !readonly && <Button ref={variant === 'c' ? manageButton : undefined} variant="tonal"
        icon={<Icon icon={FolderCopy} size={18} />}
        onClick={() => {
          setPanel('manage');
          if (variant === 'c') {
            setEditing(groups[0]);
            requestAnimationFrame(() => stepHeading.current?.focus());
          }
        }}>Управление группами</Button>}
    </div>
    {feedback}
    <div className={variant === 'b'
      ? 'grid items-start gap-4 md:grid-cols-2 lg:grid-cols-[minmax(0,1fr)_minmax(0,1.15fr)_minmax(0,1.25fr)]'
      : 'grid items-start gap-4 md:grid-cols-[minmax(0,1.45fr)_minmax(0,1fr)]'}>
      {variant === 'b' && wide && <section className={surface}>
        <h2 className={panelHeading}>Локальные группы</h2>
        <div className="py-3">{tree('filter', true)}</div>
      </section>}
      <section className={surface} aria-label="Список позиций" ref={listRef} tabIndex={-1}>
        <div className="space-y-3 px-4 py-3">
          <h2 className="text-title-medium">Позиции <span className="ml-1 text-body-medium text-on-surface-variant">{shown.length}</span></h2>
          <SearchInput ariaLabel="Поиск позиций" placeholder="Наименование или артикул" value={query} onChange={value => {
            setQuery(value);
            setAssigning(false);
          }} />
        </div>
        <div className={`${LIST_CONTAINER} divide-y divide-outline-variant border-t border-outline-variant`}>
          {shown.map(item => <ListItem key={item.id} icon={Package2} headline={item.name} selected={item.id === row?.id}
            supporting={`${item.article} · ${item.unit}${item.groups.length ? ` · Групп: ${item.groups.length}` : ' · Без группы'}`}
            onClick={() => {
              setSelectedId(item.id);
              setAssigning(false);
              if (!window.matchMedia('(min-width: 768px)').matches) {
                cardRef.current?.scrollIntoView({ block: 'start' });
                cardRef.current?.focus({ preventScroll: true });
              }
            }} />)}
          {!shown.length && <p className="p-4 text-body-medium text-on-surface-variant">В этом отборе нет позиций.</p>}
        </div>
      </section>
      {row && <section className={`${surface} focus-ring scroll-mt-4`} aria-label="Карточка позиции" ref={cardRef} tabIndex={-1}>
        <div className="flex items-start gap-3 border-b border-outline-variant bg-surface-container-low p-4">
          <span className="grid size-10 shrink-0 place-items-center rounded-lg bg-primary-container text-on-primary-container">
            <Icon icon={Package2} size={24} />
          </span>
          <div className="min-w-0">
            <h2 className="break-words text-title-medium">{row.name}</h2>
            <p className="text-body-medium text-on-surface-variant">{row.article} · {row.unit}</p>
          </div>
        </div>
        <div className="space-y-3 p-4">
          <h3 className="text-title-small">Группы BHS.CRG</h3>
          {row.status && !(variant === 'b' && assigning) &&
            <p className="text-body-medium text-on-surface-variant">{restriction[row.status]}</p>}
          {variant === 'b' && assigning ? picker(row) : <>
            {row.groups.length ? <ul className="divide-y divide-outline-variant">
              {row.groups.map(id => <li key={id} className="flex items-start gap-2 py-2 text-body-medium">
                <Icon icon={Folder} size={20} className="shrink-0 text-on-surface-variant" />
                <span className="min-w-0 break-words">{path(id)}</span>
              </li>)}
            </ul> : <p className="text-body-medium text-on-surface-variant">Без группы</p>}
            {!readonly && (!row.status || row.groups.length > 0) &&
              <Button ref={assignButton} variant="filled" onClick={() => setAssigning(true)}>
                {row.status ? 'Снять назначения' : 'Изменить группы'}
              </Button>}
          </>}
        </div>
      </section>}
    </div>
    {variant === 'a' && <SideSheet variant="modal" open={!!panel} onClose={closePanel}
      title={panel === 'manage' ? 'Управление группами' : 'Фильтр по ветке'}>
      {editing ? <div className="space-y-4">
        <h3 className="text-title-small">{editing.id ? `Изменить группу «${editing.name}»` : 'Новая группа'}</h3>
        {editor(editing, false)}
      </div> : tree(panel === 'manage' ? 'manage' : 'filter', panel === 'manage')}
    </SideSheet>}
    {row && assigning && variant !== 'b' && picker(row)}
    {editing && variant !== 'a' && editor(editing, true)}
  </div>;

  function picker(position: Position) {
    return <AssignmentPicker key={position.id} variant={variant} row={position} groups={groups}
      onCancel={closePicker} onSave={ids => {
        setPositions(current => current.map(item => item.id === position.id ? { ...item, groups: ids } : item));
        closePicker();
        setStatus('Назначения сохранены.');
      }} />;
  }
}
