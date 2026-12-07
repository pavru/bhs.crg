import { useState } from 'react';
import { Button, IconButton } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Close } from '@/shared/ui/icons';
import { groupPath, matches, restriction, type Group, type Position, type Variant } from './model';

export function AssignmentPicker({ variant, row, groups, onCancel, onSave }: {
  variant: Variant;
  row: Position;
  groups: Group[];
  onCancel: () => void;
  onSave: (ids: string[]) => void;
}) {
  const [picked, setPicked] = useState(new Set(row.groups));
  const [search, setSearch] = useState('');
  const available = row.status ? groups.filter(group => row.groups.includes(group.id)) : groups;
  const results = available.filter(group => matches(groupPath(groups, group.id), search));
  const changed = picked.size !== row.groups.length || row.groups.some(id => !picked.has(id));
  const save = () => onSave([...picked]);

  function toggle(id: string, checked: boolean) {
    setPicked(previous => {
      const next = new Set(previous);
      if (checked) next.add(id); else next.delete(id);
      return next;
    });
  }

  const body = <div className="space-y-4">
    {row.status && <p className="text-body-medium text-on-surface-variant">{restriction[row.status]}</p>}
    <div className={variant === 'c' ? 'grid gap-4 md:grid-cols-2' : 'space-y-4'}>
      <div className="min-w-0 space-y-3">
        <SearchInput ariaLabel="Поиск групп для назначения" placeholder="Название или полный путь"
          value={search} onChange={setSearch} autoFocus={variant === 'b'} />
        {variant !== 'c' && <p aria-live="polite" className="text-label-large text-on-surface-variant">Выбрано групп: {picked.size}</p>}
        <div className="divide-y divide-outline-variant rounded-lg border border-outline-variant bg-surface">
          {results.map(group => <div key={group.id} className="px-3">
            <Checkbox className="py-3 md:py-2" label={<span className="break-words">{groupPath(groups, group.id)}</span>}
              checked={picked.has(group.id)} onChange={checked => toggle(group.id, checked)} />
          </div>)}
          {!results.length && <p className="p-3 text-body-medium text-on-surface-variant">
            {search.trim() ? 'Группы по этому запросу не найдены.' : 'Нет групп для выбора.'}
          </p>}
        </div>
      </div>
      {variant === 'c' && <section className="min-w-0 self-start rounded-lg bg-surface-container-high p-4" aria-label="Выбранные группы">
        <h3 aria-live="polite" className="text-title-small">Выбрано групп: {picked.size}</h3>
        {picked.size === 0 && <p className="mt-2 text-body-medium text-on-surface-variant">Группы не выбраны.</p>}
        <ul className="mt-2 divide-y divide-outline-variant">
          {[...picked].map(id => <li key={id} className="flex items-center justify-between gap-2 py-1">
            <span className="min-w-0 break-words text-body-medium">{groupPath(groups, id)}</span>
            <IconButton icon={Close} label={`Снять назначение ${groupPath(groups, id)}`} onClick={() => toggle(id, false)} />
          </li>)}
        </ul>
      </section>}
    </div>
  </div>;

  if (variant === 'b') return <div className="space-y-4">
    {body}
    <div className="flex flex-wrap justify-end gap-2">
      <Button onClick={onCancel}>Отмена</Button>
      <Button variant="filled" disabled={!changed} onClick={save}>Сохранить назначения</Button>
    </div>
  </div>;

  return <Modal open wide title={`Группы · ${row.name}`} isDirty={changed}
    onOpenChange={open => { if (!open) onCancel(); }}
    footer={<><ModalExit /><ModalPrimary disabled={!changed} onClick={save}>Сохранить назначения</ModalPrimary></>}>
    {body}
  </Modal>;
}
