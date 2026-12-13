import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import {
  NON_PROJECT_KEY, cancelNonProjectAssignment, saveNonProjectAssignment, useNonProjectAssignments, useNonProjectCandidates,
  type NonProjectAssignment,
} from '@/shared/api/nonProjectWork';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { DateField } from '@/shared/ui/DateField';
import { SearchInput } from '@/shared/ui/SearchInput';
import { StatusText } from '@/shared/ui/StatusText';
import { Select, SelectItem } from '@/shared/ui/Select';
import { newUuid } from '@/shared/utils/localId';
import { apiError, isConflict } from '@/shared/utils/apiError';
import { NonProjectWorkChoice, type WorkInput } from './NonProjectWorkChoice';

export function NonProjectOffice({ date, onDate }: { date: string; onDate: (date: string) => void }) {
  const query = useNonProjectAssignments(false, date);
  const cache = useQueryClient();
  const day = date || query.data?.date || '';
  const [editor, setEditor] = useState<{ id: string; replacing?: NonProjectAssignment }>();
  const [cancelling, setCancelling] = useState<NonProjectAssignment>();
  const [error, setError] = useState('');
  const cancel = useMutation({
    mutationFn: cancelNonProjectAssignment,
    onSuccess: async () => { setCancelling(undefined); await cache.invalidateQueries({ queryKey: NON_PROJECT_KEY }); },
    onError: e => setError(apiError(e, 'Не удалось отменить задание.')),
  });

  return <section aria-label="Внепроектные задания" className="grid gap-3">
    <div className="flex flex-wrap items-end gap-3">
      <DateField label="Дата задания" value={day} onChange={value => { setEditor(undefined); onDate(value); }} />
      <Button disabled={!day} onClick={() => setEditor({ id: newUuid() })}>Выдать задание</Button>
    </div>
    {query.isError && <Banner tone="error">{apiError(query.error, 'Не удалось загрузить задания.')}</Banner>}
    {error && <Banner tone="error">{error}</Banner>}
    {editor && !editor.replacing && <IssueForm key={editor.id} id={editor.id} date={day}
      onClose={() => setEditor(undefined)} onIssued={() => setEditor(undefined)} />}
    {query.data?.items.map(row => <Card key={row.id} title={row.name}
      actions={!row.cancelled && <div className="flex flex-wrap justify-end gap-2">
        <Button variant="outlined" onClick={() => setEditor({ id: newUuid(), replacing: row })}>Перевыдать</Button>
        <Button variant="text" onClick={() => setCancelling(row)}>Отменить задание</Button>
      </div>}>
      <p>{row.employeeName ?? row.employeeId}</p>
      <StatusText tone={row.cancelled ? 'warning' : 'neutral'}>{row.cancelled ? 'Отменено' : 'Выдано'}</StatusText>
      <StatusText tone={row.acceptedFacts ? 'success' : 'quiet'}>{row.acceptedFacts
        ? `Выполнено · ${row.acceptedVolume == null ? 'без объёма' : [row.acceptedVolume, row.unitName].filter(value => value != null).join(' ')}`
        : 'Принятого факта пока нет'}</StatusText>
      {editor?.replacing?.id === row.id && <IssueForm key={editor.id} id={editor.id} date={day} replacing={row}
        onClose={() => setEditor(undefined)} onIssued={() => setEditor(undefined)} />}
    </Card>)}
    {query.data && !query.data.items.length && <p>На эту дату внепроектных заданий нет.</p>}
    <ConfirmDialog open={!!cancelling} onOpenChange={open => { if (!open) setCancelling(undefined); }}
      title="Отменить задание?" confirmLabel="Отменить задание"
      description="Задание станет недоступно для нового переноса. Сохранённый факт останется связан с заданием."
      onConfirm={() => cancelling ? cancel.mutateAsync(cancelling).catch(() => undefined) : undefined} />
  </section>;
}

function IssueForm({ id, date, replacing, onClose, onIssued }: {
  id: string; date: string; replacing?: NonProjectAssignment; onClose: () => void; onIssued: () => void;
}) {
  const [day, chooseDate] = useState(date);
  const [dateProblem, setDateProblem] = useState<string | null>(null);
  const [person, pickPerson] = useState(() => replacing && {
    employeeId: replacing.employeeId, name: replacing.employeeName ?? replacing.employeeId,
  });
  const [search, setSearch] = useState('');
  const [work, changeWork] = useState<WorkInput>(replacing ? {
    workTypeId: replacing.workTypeId, unitId: replacing.unitId, unitName: replacing.unitName,
    workTypeName: replacing.workTypeId ? replacing.name : undefined,
    description: replacing.workTypeId ? undefined : replacing.name,
  } : {});
  const query = useNonProjectCandidates(day, useDebouncedValue(search.trim(), 250), true);
  const items = query.data?.items ?? [];
  const options = person && !items.some(candidate => candidate.employeeId === person.employeeId)
    ? [person, ...items] : items;
  const cache = useQueryClient();
  const [problem, setProblem] = useState('');
  const issue = useMutation({
    mutationFn: () => saveNonProjectAssignment(id, {
      employeeId: person!.employeeId, date: day, workTypeId: work.workTypeId ?? undefined,
      unitId: work.unitId || undefined, description: work.description || undefined,
    }, replacing),
    onSuccess: async () => { onIssued(); await cache.invalidateQueries({ queryKey: NON_PROJECT_KEY }); },
    onError: e => {
      setProblem(apiError(e, 'Не удалось сохранить задание.'));
      if (isConflict(e)) void cache.invalidateQueries({ queryKey: [...NON_PROJECT_KEY, 'catalog', true] });
    },
  });

  return <Card title={replacing ? 'Перевыдача задания' : 'Новое внепроектное задание'} actions={<>
    <Button variant="text" onClick={onClose}>Закрыть</Button>
    <Button loading={issue.isPending} disabled={!person || !day || !!dateProblem || !(work.workTypeId || work.description?.trim())}
      onClick={() => issue.mutate()}>{replacing ? 'Перевыдать задание' : 'Выдать задание'}</Button>
  </>}>
    <DateField label="Дата выдачи задания" value={day} onChange={chooseDate} onIncomplete={setDateProblem}
      required disabled={issue.isPending} />
    <SearchInput ariaLabel="Поиск монтажника" value={search} onChange={setSearch} />
    {query.isError && <Banner tone="error">Не удалось загрузить монтажников.</Banner>}
    <Select label="Монтажник" value={person?.employeeId}
      onValueChange={value => pickPerson(options.find(candidate => candidate.employeeId === value))}>
      {options.map(candidate => <SelectItem key={candidate.employeeId} value={candidate.employeeId}>{candidate.name}</SelectItem>)}
    </Select>
    {query.data?.more && <p className="text-body-small">
      Показаны не все монтажники. Уточните имя или табельный номер.
    </p>}
    <NonProjectWorkChoice value={work} office onChange={changeWork} />
    {problem && <Banner tone="error">{problem}</Banner>}
  </Card>;
}
