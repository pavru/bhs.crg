import { useState } from 'react';
import { useDailyAssignmentWrites, useExtraAssignmentCandidates, type AssignmentEmployee,
  type AssignmentRow, type DailyAssignment } from '@/shared/api/dailyAssignments';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { apiError, isConflict } from '@/shared/utils/apiError';
import { AssignmentEditor } from './AssignmentEditor';
import { AssignmentRows } from './AssignmentRows';

export function ExtraAssignmentDay({ assignment }: { assignment: DailyAssignment }) {
  const { constructionId, date, employees } = assignment;
  const [editor, setEditor] = useState<{ person?: AssignmentEmployee; row?: AssignmentRow }>();
  const [cancel, setCancel] = useState<{ person: AssignmentEmployee; row: AssignmentRow }>();
  const [search, setSearch] = useState('');
  const [problem, setProblem] = useState('');
  const writes = useDailyAssignmentWrites(constructionId, true);
  const candidates = useExtraAssignmentCandidates(constructionId, date,
    useDebouncedValue(search.trim(), 250), !!editor && !editor.row);
  const selected = editor?.person;
  const people = candidates.data?.items ?? [];
  const options = selected && !people.some(person => person.employeeId === selected.employeeId) ? [selected, ...people] : people;
  const latest = editor?.row && employees.find(person => person.employeeId === selected?.employeeId)?.items
    .find(row => row.id === editor.row?.id);
  const busy = writes.create.isPending || writes.change.isPending;

  async function toggle(person: AssignmentEmployee, row: AssignmentRow) {
    setProblem('');
    try {
      await writes.change.mutateAsync({ row, employee: person.employeeId, date, plannedVolume: row.plannedVolume ?? null,
        excluded: !row.excluded });
    } catch (error) {
      if (isConflict(error)) await writes.refresh();
      setProblem(apiError(error, 'Не удалось изменить задание.'));
    }
  }

  return <section aria-label="Дополнительные задания" className="grid gap-3">
    {problem && <Banner tone="error" actions={[{ label: 'Перечитать задания', onClick: () => void writes.refresh() }]}>{problem}</Banner>}
    {!editor && <div><Button onClick={() => { setSearch(''); setEditor({}); }}>Новое задание</Button></div>}
    {editor && <AssignmentEditor assignment={assignment} extra employee={selected} row={editor.row} latest={latest}
      chooseEmployee={!editor.row && <>
        <SearchInput ariaLabel="Поиск монтажника" value={search} onChange={setSearch} />
        {candidates.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void candidates.refetch() }]}>
          {apiError(candidates.error, 'Не удалось загрузить монтажников.')}
        </Banner>}
        <Select label="Монтажник" value={selected?.employeeId} placeholder="Выберите работающего монтажника"
          disabled={busy || candidates.isPending || !options.length} onValueChange={id => {
            const person = options.find(item => item.employeeId === id);
            if (person) setEditor({ person: { ...person, items: [] } });
          }}>
          {options.map(person => <SelectItem key={person.employeeId} value={person.employeeId}>
            {person.name}{!person.assigned && ' · без назначения'}
          </SelectItem>)}
        </Select>
        {candidates.data && !people.length && <p className="text-body-medium">Работающие монтажники не найдены.</p>}
        {candidates.data?.more && <p className="text-body-small">Уточните имя или табельный номер.</p>}
        {selected && !selected.assigned && <p className="text-body-medium text-on-surface-variant">
          Монтажник получит доступ к этой работе на выбранную дату.
        </p>}
      </>}
      onClose={() => setEditor(undefined)} refresh={writes.refresh}
      create={draft => writes.create.mutateAsync({ ...draft, employee: selected!.employeeId, date })}
      change={(row, volume) => writes.change.mutateAsync({ row, employee: selected!.employeeId, date,
        plannedVolume: volume, excluded: row.excluded })} />}
    {employees.map(person => <Card key={person.employeeId} title={person.name} flush>
      {!person.assigned && <p className="px-4 text-body-medium text-on-surface-variant">Без назначения на дату</p>}
      <AssignmentRows rows={person.items} busy={busy} onEdit={row => setEditor({ person, row })}
        onToggle={row => row.excluded ? void toggle(person, row) : setCancel({ person, row })} />
    </Card>)}
    {!employees.length && !editor && <p className="text-body-medium text-on-surface-variant">На эту дату дополнительных заданий нет.</p>}
    <ConfirmDialog open={!!cancel} onOpenChange={open => { if (!open) setCancel(undefined); }}
      title="Отменить задание?" confirmLabel="Отменить задание" cancelLabel="Оставить задание"
      description="После обновления задание исчезнет из выдачи монтажника. Ранее сохранённый в Field факт может быть доставлен по подтверждению, полученному до отмены."
      onConfirm={() => cancel ? toggle(cancel.person, cancel.row) : undefined} />
  </section>;
}
