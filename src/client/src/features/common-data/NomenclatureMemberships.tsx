import { useState } from 'react';
import { useCan } from '@/shared/api/access';
import {
  matchesNomenclaturePath, nomenclaturePath, useNomenclatureAssignments, useNomenclatureGroups,
  useSaveNomenclatureAssignments, type NomenclatureAssignments, type NomenclatureGroup,
} from '@/shared/api/nomenclatureGroups';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { SearchInput } from '@/shared/ui/SearchInput';
import { apiError, isConflict } from '@/shared/utils/apiError';

const reasons = {
  archived: 'Карточка в архиве. Сохранённые назначения можно снять.',
  'outside-family': 'Карточка вне семейства номенклатуры. Сохранённые назначения можно снять.',
  'role-unavailable': 'Роль справочника не обеспечена. Сохранённые назначения можно снять.',
};

export function NomenclatureMemberships({ id, name, declared = true }: { id: string; name: string; declared?: boolean }) {
  const canEdit = useCan().permission('core.nomenclature.edit');
  const assignments = useNomenclatureAssignments(id);
  const current = assignments.data;
  const visible = !!current && (current.groupIds.length > 0 || !current.ineligibility || current.ineligibility === 'archived');
  const groups = useNomenclatureGroups(visible);
  const [editing, setEditing] = useState(false);
  if (declared && (assignments.isPending || assignments.isError)) return <section aria-label="Группы BHS.CRG"
    className="space-y-3 border-b border-outline-variant px-6 py-4">
    <h3 className="text-title-small">Группы BHS.CRG</h3>
    {assignments.isError
      ? <p role="alert" className="text-body-medium text-error">{apiError(assignments.error, 'Назначения не загрузились')}</p>
      : <p role="status" className="text-body-medium">Читаем назначения…</p>}
  </section>;
  if (!visible || !current) return null;

  return <section aria-label="Группы BHS.CRG" className="space-y-3 border-b border-outline-variant px-6 py-4">
    <h3 className="text-title-small">Группы BHS.CRG</h3>
    {current.ineligibility && <p className="text-body-medium text-on-surface-variant">{reasons[current.ineligibility]}</p>}
    {groups.isError && <p role="alert" className="text-error">{apiError(groups.error, 'Группы не загрузились')}</p>}
    {groups.isPending && <p role="status">Загрузка групп…</p>}
    {groups.data && (current.groupIds.length ? <ul className="space-y-1">
      {groups.data.filter(group => current.groupIds.includes(group.id)).map(group =>
        <li key={group.id} className="break-words text-body-medium">{nomenclaturePath(group)}</li>)}
    </ul> : <p className="text-body-medium text-on-surface-variant">Без группы</p>)}
    {canEdit && groups.data && (!current.ineligibility || current.groupIds.length > 0) &&
      <Button variant="tonal" onClick={() => setEditing(true)}>
        {current.ineligibility ? 'Снять назначения' : 'Изменить группы'}
      </Button>}
    {editing && groups.data && <AssignmentEditor id={id} name={name} initial={current} groups={groups.data}
      onClose={() => setEditing(false)} reload={async () => {
        const [fresh] = await Promise.all([assignments.refetch(), groups.refetch()]);
        return fresh.isSuccess ? fresh.data : undefined;
      }} />}
  </section>;
}

function AssignmentEditor({ id, name, initial, groups, onClose, reload }: {
  id: string; name: string; initial: NomenclatureAssignments; groups: NomenclatureGroup[];
  onClose: () => void; reload: () => Promise<NomenclatureAssignments | undefined>;
}) {
  const [snapshot, setSnapshot] = useState(initial);
  const [picked, setPicked] = useState(initial.groupIds);
  const [search, setSearch] = useState('');
  const [error, setError] = useState('');
  const [refreshing, setRefreshing] = useState(false);
  const save = useSaveNomenclatureAssignments(id);
  const changed = picked.length !== snapshot.groupIds.length || picked.some(group => !snapshot.groupIds.includes(group));
  const options = groups.filter(group => (!snapshot.ineligibility || snapshot.groupIds.includes(group.id))
    && matchesNomenclaturePath(group, search));

  async function submit() {
    setError('');
    try {
      await save.mutateAsync({ version: snapshot.version, groupIds: picked });
      onClose();
    } catch (failure) {
      if (isConflict(failure)) {
        setRefreshing(true);
        const fresh = await reload();
        setRefreshing(false);
        if (fresh) {
          setSnapshot(fresh);
          setPicked(fresh.groupIds);
        }
      }
      setError(apiError(failure, 'Не удалось сохранить назначения'));
    }
  }

  return <Modal open wide isDirty={changed} title={`Группы · ${name}`} busy={save.isPending || refreshing}
    onOpenChange={open => { if (!open) onClose(); }}
    footer={<><ModalExit /><ModalPrimary disabled={!changed || refreshing}
      onClick={() => void submit()}>Сохранить назначения</ModalPrimary></>}>
    <div className="space-y-3">
      {error && <p role="alert" className="text-error">{error}</p>}
      {snapshot.ineligibility && <p className="text-body-medium text-on-surface-variant">{reasons[snapshot.ineligibility]}</p>}
      <SearchInput value={search} onChange={setSearch} ariaLabel="Поиск групп для назначения"
        placeholder="Название или полный путь" />
      <p aria-live="polite" className="text-body-medium">Выбрано групп: {picked.length}</p>
      <div className="divide-y divide-outline-variant">
        {options.map(group => <Checkbox key={group.id} className="py-3" checked={picked.includes(group.id)}
          label={<span className="break-words">{nomenclaturePath(group)}</span>}
          onChange={checked => setPicked(current => checked ? [...current, group.id] : current.filter(value => value !== group.id))} />)}
        {!options.length && <p className="text-body-medium text-on-surface-variant">
          {search.trim() ? 'Группы по запросу не найдены.' : 'Нет групп для выбора.'}
        </p>}
      </div>
    </div>
  </Modal>;
}
