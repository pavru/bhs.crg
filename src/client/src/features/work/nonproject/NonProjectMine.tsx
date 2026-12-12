import { useRef, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import {
  NON_PROJECT_KEY, actOnNonProjectReport, saveNonProjectReport, useNonProjectAssignments, useNonProjectReports,
  type NonProjectAssignment, type NonProjectLine, type NonProjectReport,
} from '@/shared/api/nonProjectWork';
import type { ReportShift } from '@/shared/api/workReports';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { DateField } from '@/shared/ui/DateField';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { StatusText } from '@/shared/ui/StatusText';
import { newUuid } from '@/shared/utils/localId';
import { apiError } from '@/shared/utils/apiError';
import { reportShifts, reportStatuses } from '../entry/reportPresentation';
import { NonProjectWorkChoice } from './NonProjectWorkChoice';

export function NonProjectMine({ date = '', reportsOnly = false }: { date?: string; reportsOnly?: boolean }) {
  const [pickedDate, pickDate] = useState('');
  const chosenDate = reportsOnly ? pickedDate : date;
  const offers = useNonProjectAssignments(true, chosenDate);
  const reports = useNonProjectReports();
  const [opened, open] = useState<{ date: string; shift: ReportShift; assignment?: NonProjectAssignment }>();
  const day = chosenDate || offers.data?.date || '';
  const shown = opened?.date === day ? opened : undefined;
  const current = reports.data?.find(r => r.date === day && r.shift === shown?.shift);
  const ownReports = reports.data?.filter(r => r.date === day) ?? [];

  return <section aria-label="Внепроектные работы" className="grid gap-3">
    <Card title={reportsOnly ? 'Внепроектные отчёты' : 'Внепроектные задания'}>
      {reportsOnly && <DateField label="Дата начала смены" value={day} onChange={value => { pickDate(value); open(undefined); }} />}
      {offers.isError && <Banner tone="error">{apiError(offers.error, 'Не удалось прочитать внепроектные задания.')}</Banner>}
      {reports.isError && <Banner tone="error">{apiError(reports.error, 'Не удалось прочитать внепроектные отчёты.')}</Banner>}
      {!reportsOnly && offers.data?.items.filter(row => row.id).map(row => <Card title={row.name} key={row.id}>
        {row.cancelled ? <StatusText tone="warning">Задание отменено</StatusText> : <Button variant="tonal" disabled={!reports.data} onClick={() =>
          open({ date: day, assignment: row, shift: shown?.shift ?? 'day' })}>В отчёт</Button>}
        {shown && shown.assignment?.id === row.id && <Editor key={day + '/' + shown.shift + '/' + row.id} day={day} shift={shown.shift}
          report={current} assignment={row} onShift={shift => open({ ...shown, shift })} />}
      </Card>)}
      {reportsOnly && ownReports.map(r => <Button variant="outlined" key={r.id} onClick={() => open({ date: day, shift: r.shift })}>
        {reportShifts[r.shift]} · {reportStatuses[r.status]}
      </Button>)}
      {day && reports.data && <div>
        <Button variant="tonal" onClick={() => open({ date: day, shift: shown?.shift ?? 'day' })}>
          {ownReports.length ? 'Открыть внепроектный отчёт' : 'Создать внепроектный отчёт'}
        </Button>
      </div>}
      {shown && !shown.assignment && <Editor key={day + '/' + shown.shift} day={day} shift={shown.shift}
        report={current} onShift={shift => open({ ...shown, shift })} />}
    </Card>
  </section>;
}

function initialLines(report?: NonProjectReport, assignment?: NonProjectAssignment): NonProjectLine[] {
  const lines = report?.lines ?? [];
  if (!assignment || assignment.cancelled || lines.some(line => line.dailyAssignmentId === assignment.id)) return lines;
  return [...lines, {
    id: newUuid(), dailyAssignmentId: assignment.id, workTypeId: assignment.workTypeId,
    unitId: assignment.unitId, description: assignment.workTypeId ? null : assignment.name,
    workTypeName: assignment.workTypeId ? assignment.name : null,
  }];
}

function workMatches(line: NonProjectLine, original: {
  workTypeId?: string | null; unitId?: string | null; description?: string | null;
}) {
  return (line.workTypeId ?? null) === (original.workTypeId ?? null) &&
    (line.workTypeId ? line.unitId === original.unitId : line.description?.trim() === original.description?.trim());
}

function Editor({ day, shift, report, assignment, onShift }: {
  day: string; shift: ReportShift; report?: NonProjectReport; assignment?: NonProjectAssignment;
  onShift: (shift: ReportShift) => void;
}) {
  const [saved, setSaved] = useState(report);
  const [id] = useState(() => report?.id ?? newUuid());
  const [lines, edit] = useState(() => initialLines(report, report?.status === 'accepted' ? undefined : assignment));
  const [hours, setHours] = useState(report?.hours == null ? '' : String(report.hours));
  const [repair, setRepair] = useState(false);
  const [problem, setProblem] = useState('');
  const [message, setMessage] = useState('');
  const operation = useRef<{ content: string; id: string } | undefined>(undefined);
  const status = saved?.status ?? 'draft';
  const readOnly = status === 'accepted' && !repair;
  const originalById = new Map(saved?.lines.map(line => [line.id, line]));
  const detached = new Set(lines.filter(line => {
    if (!line.dailyAssignmentId) return false;
    const original = originalById.get(line.id);
    if (original?.dailyAssignmentId === line.dailyAssignmentId) return !workMatches(line, original);
    return assignment?.id === line.dailyAssignmentId && !workMatches(line, {
      workTypeId: assignment.workTypeId, unitId: assignment.unitId, description: assignment.name,
    });
  }).map(line => line.id));
  const cache = useQueryClient();
  const write = useMutation({
    mutationFn: async (submit: boolean) => {
      const outgoing = lines.map(line => detached.has(line.id) ? { ...line, dailyAssignmentId: null } : line);
      if (assignment?.cancelled && outgoing.some(l => l.dailyAssignmentId === assignment.id)
        && !saved?.lines.some(l => l.dailyAssignmentId === assignment.id)) {
        throw new Error('Задание отменено. Уберите новую связанную строку перед сохранением.');
      }
      const body = { date: day, shift, hours: hours === '' ? null : Number(hours), note: saved?.note, lines: outgoing };
      const content = JSON.stringify(body);
      if (operation.current?.content !== content) operation.current = { content, id: newUuid() };
      const result = await saveNonProjectReport(id, saved?.version ?? '0', { ...body, changeId: operation.current.id });
      setSaved(result);
      edit(result.lines);
      if (submit) {
        const submitted = await actOnNonProjectReport(id, result.version, 'submit', newUuid());
        setSaved(submitted);
        return submitted;
      }
      return result;
    },
    onSuccess: async result => {
      operation.current = undefined;
      setRepair(false);
      setMessage(result.status === 'submitted' ? 'Отчёт подан на приёмку.' : 'Отчёт сохранён.');
      await cache.invalidateQueries({ queryKey: NON_PROJECT_KEY });
      await cache.invalidateQueries({ queryKey: ['work', 'summary'] });
    },
    onError: error => setProblem(apiError(error, error instanceof Error ? error.message : 'Не удалось сохранить отчёт.')),
  });

  function changeLine(id: string, patch: Partial<NonProjectLine>) {
    edit(previous => previous.map(line => line.id === id ? { ...line, ...patch } : line));
  }

  const needsHours = saved?.status === 'accepted' || saved?.status === 'submitted';
  const valid = (!needsHours || hours !== '') && lines.every(l => l.workTypeId || l.description?.trim());

  function startRepair() {
    edit(initialLines(saved, assignment));
    setRepair(true);
  }
  function save(submit: boolean) {
    setProblem('');
    setMessage('');
    write.mutate(submit);
  }

  return <Card variant="filled" title={`Вне проекта · ${formatDatePrecise(day)}`}>
    <Select label="Смена" value={shift} onValueChange={value => onShift(value === 'night' ? 'night' : 'day')}>
      <SelectItem value="day">Дневная</SelectItem><SelectItem value="night">Ночная</SelectItem>
    </Select>
    <StatusText tone={status === 'accepted' ? 'success' : status === 'returned' ? 'warning' : 'neutral'}>
      {reportStatuses[status]}
    </StatusText>
    {saved?.returnComment && <Banner tone="warning">{saved.returnComment}</Banner>}
    {readOnly ? <Button variant="outlined" onClick={startRepair}>Исправить отчёт</Button>
      : saved?.status === 'accepted' && <Banner tone="info">Сохранение изменений вернёт отчёт в приёмку.</Banner>}
    {lines.map(line => <Card key={line.id} title={line.description || line.workTypeName || 'Работа'}>
      {line.assignmentCancelled && <StatusText tone="warning">Задание отменено</StatusText>}
      {readOnly ? <p>{line.volume ?? 'Без объёма'}</p> : <>
        <NonProjectWorkChoice value={line} onChange={work => {
          const sameUnit = (work.workTypeId ?? null) === (line.workTypeId ?? null) &&
            (work.unitId ?? null) === (line.unitId ?? null);
          changeLine(line.id, { ...work, volume: sameUnit ? line.volume : null });
        }} />
        {detached.has(line.id) && <StatusText tone="warning">
          После сохранения работа потеряет связь с заданием.
        </StatusText>}
        {line.workTypeId && <TextField type="number" step="0.0001" min="0.0001" label="Объём (необязательно)"
          value={line.volume ?? ''} onChange={event => changeLine(line.id,
            { volume: event.target.value ? Number(event.target.value) : null })} />}
        <Button variant="text" onClick={() => edit(lines.filter(item => item.id !== line.id))}>Убрать строку</Button>
      </>}
    </Card>)}
    {!readOnly && <>
      <Button variant="tonal" onClick={() => edit([...lines, { id: newUuid(), description: '' }])}>Добавить свою работу</Button>
      <TextField type="number" step="0.01" min="0" max="24" label="Часы за смену" value={hours}
        onChange={event => setHours(event.target.value)} />
      <div className="flex flex-wrap gap-2">
        <Button variant="outlined" loading={write.isPending} disabled={!valid} onClick={() => save(false)}>Сохранить</Button>
        {(!saved || saved.status === 'draft' || saved.status === 'returned') &&
          <Button loading={write.isPending} disabled={!valid || !lines.length || hours === ''}
            onClick={() => save(true)}>Подать на приёмку</Button>}
      </div>
    </>}
    {readOnly && <p>Часы за смену · {hours}</p>}
    {problem && <Banner tone="error">{problem}</Banner>}
    {message && <Banner tone="info">{message}</Banner>}
  </Card>;
}
