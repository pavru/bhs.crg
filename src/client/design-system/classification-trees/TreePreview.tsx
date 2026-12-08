import { useState } from 'react';
import { Button, IconButton } from '@/shared/ui/Button';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { PageHeader } from '@/shared/ui/PageHeader';
import { Select, SelectItem } from '@/shared/ui/Select';
import { SideSheet } from '@/shared/ui/SideSheet';
import { TextField } from '@/shared/ui/TextField';
import { ArrowBack, Folder } from '@/shared/ui/icons';
import { newLocalId } from '@/shared/utils/localId';
import { GroupEditor, GroupTree } from '../nomenclature-groups/GroupTree';
import type { Group, Variant } from '../nomenclature-groups/model';

type Tree = { code: string; label: string; groups: Group[] };

const trees: Tree[] = [
  { code: 'equipment', label: 'Оборудование', groups: [
    { id: 'electric', name: 'Электрооборудование', parent: '' },
    { id: 'board', name: 'Распределительные щиты', parent: 'electric' },
    { id: 'meter', name: 'Приборы учёта', parent: '' },
  ] },
  { code: 'storage', label: 'Места хранения', groups: [] },
];
const panel = 'min-w-0 overflow-hidden rounded-lg border border-outline-variant bg-surface';
const blank = { code: '', label: '' };

export function TreePreview({ variant }: { variant: Variant }) {
  const [values, setValues] = useState(trees);
  const [catalog, setCatalog] = useState(false);
  const [current, setCurrent] = useState(variant === 'c' ? 'equipment' : '');
  const [readonly, setReadonly] = useState(false);
  const [draft, setDraft] = useState<typeof blank>();
  const [group, setGroup] = useState<Group>();
  const [selected, setSelected] = useState('');
  const currentTree = values.find(tree => tree.code === current);
  const code = draft?.code.trim() ?? '';
  const label = draft?.label.trim() ?? '';
  const duplicate = [...values.map(tree => tree.code), 'nomenclature', 'work-type'].includes(code);

  function openTree(id: string) {
    setCurrent(id);
    setGroup(undefined);
    setSelected('');
  }

  function addTree() {
    setValues([...values, { code, label, groups: [] }]);
    setDraft(undefined);
    if (variant !== 'a') {
      if (variant === 'b') setCatalog(true);
      openTree(code);
    }
  }

  function updateGroups(update: (groups: Group[]) => Group[]) {
    setValues(previous => previous.map(tree => tree.code === current
      ? { ...tree, groups: update(tree.groups) } : tree));
    setGroup(undefined);
  }

  const tree = currentTree && <div className="space-y-3">
    <p className="px-2 text-body-medium text-on-surface-variant">Подключение к карточкам будет доступно позже.</p>
    {readonly && <p className="px-2 text-body-medium text-on-surface-variant">Только чтение</p>}
    <GroupTree key={current} mode="manage" groups={currentTree.groups} selected={selected}
      onChoose={setSelected} onEdit={readonly ? undefined : setGroup}
      onCreate={readonly ? undefined : () => setGroup({ id: '', name: '', parent: selected })} />
  </div>;

  const valueList = <section className={panel} aria-label={catalog ? 'Пользовательские деревья' : 'Значения перечисления'}>
    <div className="flex flex-wrap items-center justify-between gap-2 border-b border-outline-variant p-4">
      <h2 className="text-title-medium">{catalog ? 'Пользовательские деревья' : 'Значения перечисления'}</h2>
      {!readonly && !catalog && <Button variant="tonal" onClick={() => setDraft(blank)}>Добавить значение</Button>}
      {!readonly && catalog && <Button onClick={() => setCatalog(false)}>Настроить перечисление</Button>}
    </div>
    {!catalog && <>
      <ListItem passive headline="Номенклатура" supporting="nomenclature · Системное значение" />
      <ListItem passive headline="Вид работ" supporting="work-type · Системное значение" />
    </>}
    {values.map(value => variant === 'a'
      ? <ListItem key={value.code} headline={value.label} supporting={value.code} icon={Folder}
          selected={value.code === current} onClick={() => openTree(value.code)} hint="Открыть дерево" />
      : <ListItem key={value.code} headline={value.label} supporting={value.code} icon={Folder}
          selected={value.code === current} onClick={variant === 'c' || catalog
            ? () => openTree(value.code) : () => { setCatalog(true); openTree(value.code); }} />)}
  </section>;

  return <main className="mx-auto max-w-screen-2xl space-y-4 p-4 text-on-surface md:p-6">
    <div className="flex flex-wrap items-end justify-between gap-3">
      <PageHeader className="min-w-56 flex-1"
        title={catalog ? 'Деревья групп' : 'Дерево групп'}
        subtitle={catalog ? 'Общие данные' : 'Типы полей · Перечисления'} />
      <div className="w-full sm:w-56">
        <Select label="Права в макете" value={readonly ? 'read' : 'edit'} onValueChange={value => {
          setReadonly(value === 'read');
          setGroup(undefined);
          setDraft(undefined);
          if (variant === 'b' && value === 'read') setCatalog(true);
        }}>
          <SelectItem value="edit">Чтение и правка</SelectItem>
          <SelectItem value="read">Только чтение</SelectItem>
        </Select>
      </div>
    </div>
    {variant === 'b' && !catalog && <Button variant="outlined" onClick={() => setCatalog(true)}>Общие данные → Деревья групп</Button>}
    <div className={variant === 'c' || catalog ? 'grid items-start gap-4 md:grid-cols-2' : 'max-w-screen-md'}>
      {valueList}
      {(variant === 'c' || catalog) && <section className={panel} aria-label="Группы выбранного дерева">
        <div className="flex items-center gap-2 border-b border-outline-variant p-4">
          {catalog && currentTree && <IconButton label="Снять выбор дерева" icon={ArrowBack} onClick={() => openTree('')} />}
          <h2 className="text-title-medium">{currentTree?.label ?? 'Дерево групп'}</h2>
        </div>
        <div className="p-3">{tree ?? <p className="p-2 text-body-medium text-on-surface-variant">Выберите дерево в списке.</p>}</div>
      </section>}
    </div>
    {variant === 'a' && <SideSheet variant="modal" open={!!currentTree && !group} onClose={() => openTree('')} title={currentTree?.label ?? 'Дерево групп'}>{tree}</SideSheet>}
    {draft && <Modal open title="Добавить значение" isDirty={!!(draft.code || draft.label)}
      onOpenChange={open => { if (!open) setDraft(undefined); }}
      footer={<><ModalExit /><ModalPrimary disabled={!code || !label || duplicate} onClick={addTree}>Сохранить</ModalPrimary></>}>
      <div className="space-y-4">
        <TextField label="Код дерева" value={draft.code} hint="После сохранения код закрепляется."
          error={duplicate ? 'Такой код уже существует.' : undefined}
          onChange={event => setDraft({ ...draft, code: event.currentTarget.value })} />
        <TextField label="Название" value={draft.label} onChange={event => setDraft({ ...draft, label: event.currentTarget.value })} />
      </div>
    </Modal>}
    {group && currentTree && <GroupEditor group={group} groups={currentTree.groups} rows={[]} inDialog
      onCancel={() => setGroup(undefined)}
      onSave={input => {
        const id = input.id || newLocalId();
        updateGroups(groups => input.id ? groups.map(item => item.id === id ? input : item) : [...groups, { ...input, id }]);
        setSelected(id);
      }}
      onArchive={() => {
        updateGroups(groups => groups.filter(item => item.id !== group.id));
        setSelected('');
      }} />}
  </main>;
}
