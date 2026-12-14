import { useEffect, useRef, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import {
  NON_PROJECT_KEY, actOnNonProjectReport, readNonProjectReport, saveNonProjectReport, useNonProjectAssignments, useNonProjectReports,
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
import { apiError, isConflict } from '@/shared/utils/apiError';
import { reportShifts, reportStatuses } from '../entry/reportPresentation';
import { ReportComparison } from './ReportComparison';
import { NonProjectWorkChoice } from './NonProjectWorkChoice';

interface Draft {
  id: string;
  saved?: NonProjectReport;
  lines: NonProjectLine[];
  hours: string;
  repair: boolean;
  busy?: boolean;
  problem?: string;
  message?: string;
  conflictId?: string;
  compareAll?: boolean;
  saveUnconfirmed?: boolean;
  operation?: { content: string; id: string; lines: NonProjectLine[] };
}

function draftOf(saved?: NonProjectReport): Draft {
  return {
    saved, id: saved?.id ?? newUuid(), lines: saved?.lines ?? [],
    hours: saved?.hours == null ? '' : String(saved.hours), repair: false, saveUnconfirmed: undefined,
  };
}

function hasChanges({ saved, hours, lines }: Draft) {
  return hours !== String(saved?.hours ?? '') ||
    (lines !== saved?.lines && JSON.stringify(lines) !== JSON.stringify(saved?.lines ?? []));
}

// Версия записи непрозрачна. Порядок снимков задаёт seq, в том числе пока
// обновляется список после успешного сохранения.
function currentDraft(draft: Draft | undefined, latest: NonProjectReport | undefined): Draft {
  if (!draft) return draftOf(latest);
  const saved = draft.saved;
  if (!latest || saved?.version === latest.version || draft.busy || draft.repair || draft.operation ||
    draft.conflictId || draft.problem) return draft;
  if (saved?.seq != null && latest.seq != null && latest.seq < saved.seq) return draft;
  return hasChanges(draft) ? draft : draftOf(latest);
}

export function NonProjectMine({ date = '', reportsOnly = false, enabled = true }: {
  date?: string; reportsOnly?: boolean; enabled?: boolean;
}) {
  const [pickedDate, pickDate] = useState<string>();
  const [dateProblem, setDateProblem] = useState<string | null>(null);
  const chosenDate = reportsOnly ? pickedDate : date || undefined;
  const offers = useNonProjectAssignments(true, chosenDate ?? '', enabled);
  const reports = useNonProjectReports(enabled);
  const [opened, setOpened] = useState<{ date: string; shift: ReportShift; assignmentId?: string }>();
  const [drafts, setDrafts] = useState<Record<string, Draft>>({});
  // При смене даты ждём подтверждения связи с сотрудником, сохраняя ввод по другим сменам.
  if (!enabled) return null;
  const day = chosenDate ?? offers.data?.date ?? '';
  const shown = opened?.date === day ? opened : undefined;
  const ownReports = reports.data?.filter(r => r.date === day) ?? [];
  // Закрытие действует на обе смены и не меняет версию отчёта.
  const periodClosed = ownReports.some(row => row.periodClosed);
  const assignments = offers.data?.items ?? [];
  const selected = assignments.find(row => row.id === shown?.assignmentId);

  function open(shift: ReportShift, assignment?: NonProjectAssignment) {
    const key = day + '/' + shift;
    const draft = currentDraft(drafts[key], ownReports.find(row => row.shift === shift));
    if (draft.busy) return;
    const readOnly = periodClosed || (draft.saved?.status === 'accepted' && !draft.repair);
    const lines = readOnly ? draft.lines : transfer(draft.lines, assignment);
    setDrafts(all => ({ ...all, [key]: { ...draft, lines, message: undefined } }));
    setOpened({ date: day, shift, assignmentId: assignment?.id });
  }

  function editor(shift: ReportShift) {
    const key = day + '/' + shift;
    const stored = drafts[key];
    const latest = ownReports.find(row => row.shift === shift);
    const draft = currentDraft(stored, latest);
    return <Editor key={key} day={day} dateInvalid={!!dateProblem || !day} shift={shift} draft={draft} assignments={assignments}
      periodClosed={periodClosed} assignment={selected} onShift={next => open(next, selected)}
      update={patch => setDrafts(all => {
        // Первое изменение после обновления списка должно опираться на показанную версию.
        const current = all[key] === stored ? draft : all[key];
        const changes = typeof patch === 'function' ? patch(current) : patch;
        return { ...all, [key]: { ...current, ...changes } };
      })} />;
  }

  return <section aria-label="Внепроектные работы" className="grid gap-3">
    <Card title={reportsOnly ? 'Внепроектные отчёты' : 'Внепроектные задания'}>
      {reportsOnly && <DateField label="Дата начала смены" required value={day} onIncomplete={setDateProblem}
        onChange={value => { if (value !== day) { pickDate(value); setOpened(undefined); } }} />}
      {offers.isError && <Banner tone="error">{apiError(offers.error, 'Не удалось прочитать внепроектные задания.')}</Banner>}
      {reports.isError && <Banner tone="error">{apiError(reports.error, 'Не удалось прочитать внепроектные отчёты.')}</Banner>}
      {!reportsOnly && offers.data?.items.filter(row => row.id).map(row => <Card title={row.name} key={row.id}
        actions={!periodClosed && !row.cancelled && <Button variant="tonal" disabled={!reports.data}
          onClick={() => open(shown?.shift ?? 'day', row)}>В отчёт</Button>}>
        {row.cancelled && <StatusText tone="warning">Задание отменено</StatusText>}
        {shown && selected?.id === row.id && editor(shown.shift)}
      </Card>)}
      {reportsOnly && ownReports.map(r => <Button variant="outlined" key={r.id} onClick={() => open(r.shift)}>
        {reportShifts[r.shift]} · {reportStatuses[r.status]}
      </Button>)}
      {day && reports.data && <div>
        <Button variant="tonal" onClick={() => open(shown?.shift ?? ownReports[0]?.shift ?? 'day')}>
          {ownReports.length ? 'Открыть внепроектный отчёт' : 'Создать внепроектный отчёт'}
        </Button>
      </div>}
      {shown && (!selected || reportsOnly) && editor(shown.shift)}
    </Card>
  </section>;
}

function transfer(lines: NonProjectLine[], assignment?: NonProjectAssignment): NonProjectLine[] {
  if (!assignment || assignment.cancelled || lines.some(line => line.dailyAssignmentId === assignment.id)) return lines;
  return [...lines, {
    id: newUuid(), dailyAssignmentId: assignment.id, workTypeId: assignment.workTypeId,
    unitId: assignment.unitId, unitName: assignment.unitName, description: assignment.workTypeId ? null : assignment.name,
    workTypeName: assignment.workTypeId ? assignment.name : null,
  }];
}

function workMatches(line: NonProjectLine, original: {
  workTypeId?: string | null; unitId?: string | null; description?: string | null;
}) {
  return (line.workTypeId ?? null) === (original.workTypeId ?? null) &&
    (line.workTypeId ? line.unitId === original.unitId : line.description?.trim() === original.description?.trim());
}

function Editor({ day, dateInvalid, shift, periodClosed, draft, assignment, assignments, onShift, update }: {
  day: string; dateInvalid: boolean; shift: ReportShift; periodClosed: boolean; draft: Draft; assignment?: NonProjectAssignment;
  assignments: NonProjectAssignment[]; onShift: (shift: ReportShift) => void;
  update: (patch: Partial<Draft> | ((current: Draft) => Partial<Draft>)) => void;
}) {
  const { saved, id, lines, hours, repair, problem, message, conflictId } = draft;
  const focused = useRef<HTMLDivElement>(null);
  const target = lines.find(line => line.dailyAssignmentId && line.dailyAssignmentId === assignment?.id);
  useEffect(() => {
    focused.current?.scrollIntoView?.({ block: 'nearest' });
  }, [target?.id, repair]);
  const status = saved?.status ?? 'draft';
  const cache = useQueryClient();
  const compare = useMutation({
    mutationFn: readNonProjectReport,
    onSuccess: fresh => {
      if (fresh.date === day && fresh.periodClosed !== undefined && fresh.periodClosed !== periodClosed)
        void cache.invalidateQueries({ queryKey: [...NON_PROJECT_KEY, 'reports'] });
    },
  });
  const closed = periodClosed || (compare.data?.date === day && compare.data.periodClosed);
  const readOnly = closed || (status === 'accepted' && !repair);
  const originalById = new Map(saved?.lines.map(line => [line.id, line]));
  const assignmentById = new Map(assignments.map(row => [row.id, row]));

  function originalWork(line: NonProjectLine) {
    const savedLine = originalById.get(line.id);
    if (savedLine) return savedLine;
    const source = line.dailyAssignmentId ? assignmentById.get(line.dailyAssignmentId) : undefined;
    return source && { workTypeId: source.workTypeId, unitId: source.unitId, unitName: source.unitName, workTypeName: source.name };
  }

  const detached = new Set(lines.filter(line => {
    if (!line.dailyAssignmentId) return false;
    const original = originalById.get(line.id);
    if (original?.dailyAssignmentId === line.dailyAssignmentId) return !workMatches(line, original);
    const source = assignmentById.get(line.dailyAssignmentId);
    return source && !workMatches(line, {
      workTypeId: source.workTypeId, unitId: source.unitId, description: source.name,
    });
  }).map(line => line.id));
  const outgoing = lines.map(line => detached.has(line.id) ? { ...line, dailyAssignmentId: null } : line);
  const write = useMutation({
    mutationFn: async (submit: boolean) => {
      // Потерянный ответ мог уже закрепить связь. Повтор и проверку версии
      // такой строки решает сервер, даже если задание тем временем отменили.
      if (outgoing.some(line => line.dailyAssignmentId &&
        assignments.some(row => row.id === line.dailyAssignmentId && row.cancelled) &&
        originalById.get(line.id)?.dailyAssignmentId !== line.dailyAssignmentId &&
        !draft.operation?.lines.some(old => old.id === line.id && old.dailyAssignmentId === line.dailyAssignmentId))) {
        if (saved) {
          update({ conflictId: saved.id, problem: 'Задание отменили. Сверьте строки отчёта перед сохранением.' });
          return null;
        }
        throw new Error('Задание отменено. Уберите новую связанную строку перед сохранением.');
      }
      const body = { date: day, shift, hours: hours === '' ? null : Number(hours), note: saved?.note, lines: outgoing };
      const content = JSON.stringify(body);
      const operation = draft.operation?.content === content ? draft.operation : { content, id: newUuid(), lines: outgoing };
      update({ operation, busy: true });
      const result = await saveNonProjectReport(id, saved?.version ?? '0', { ...body, changeId: operation.id }).catch(error => {
        const status = (error as { response?: { status?: number } })?.response?.status;
        // Потеря ответа или ошибка сервера не подтверждают, что записи не было.
        if (status === undefined || status >= 500) update({ saveUnconfirmed: true });
        throw error;
      });
      // При повторе сервер возвращает текущий отчёт, который мог измениться после записи.
      if (result.replayed && result.appliedVersion !== result.version) {
        update({
          busy: false, conflictId: result.id, compareAll: true, operation: undefined, saveUnconfirmed: undefined,
          problem: 'Запись подтверждена. Перед продолжением сверьте отчёт с актуальной версией.',
        });
        return null;
      }
      update({ saved: result, lines: result.lines, operation: undefined, saveUnconfirmed: undefined });
      if (!submit) return result;
      try {
        return await actOnNonProjectReport(id, result.version, 'submit', newUuid());
      } catch (error) {
        // PUT уже стал базой формы. При конфликте подачи даём восстановить и совпадавшие с ним значения.
        if (isConflict(error)) update({ compareAll: true });
        throw error;
      }
    },
    onSuccess: async result => {
      if (!result) return;
      update({ ...draftOf(result), busy: false, message: result.status === 'submitted' ? 'Отчёт подан на приёмку.' : 'Отчёт сохранён.' });
      await cache.invalidateQueries({ queryKey: NON_PROJECT_KEY });
      await cache.invalidateQueries({ queryKey: ['work', 'summary'] });
    },
    onError: error => {
      const data = (error as { response?: { data?: { existingId?: string; code?: string } } }).response?.data;
      update(current => {
        const needsComparison = (isConflict(error) && data?.code !== 'directory-missing') || data?.code === 'assignment-cancelled';
        const conflictId = needsComparison ? data?.existingId ?? current.saved?.id : undefined;
        // При неопределённом исходе PUT значения из исходной версии тоже
        // могли быть перезаписаны сервером. Даём выбрать их явно.
        return {
          busy: false, conflictId,
          compareAll: current.compareAll || (conflictId === current.id && (!current.saved || current.saveUnconfirmed)),
          problem: apiError(error, error instanceof Error ? error.message : 'Не удалось сохранить отчёт.'),
        };
      });
    },
  });

  function changeLine(id: string, patch: Partial<NonProjectLine>) {
    update({ lines: lines.map(line => line.id === id ? { ...line, ...patch } : line) });
  }

  const needsHours = saved?.status === 'accepted' || saved?.status === 'submitted';
  const valid = !dateInvalid && (!needsHours || hours !== '') && lines.every(l => l.workTypeId || l.description?.trim());

  function startRepair() {
    update({ lines: transfer(lines, assignment), repair: true });
  }
  function save(submit: boolean) {
    update({ problem: undefined, message: undefined });
    compare.reset();
    write.mutate(submit);
  }

  const actions = closed ? null : readOnly
    ? <Button variant="outlined" onClick={startRepair}>Исправить отчёт</Button>
    : <div className="flex flex-wrap justify-end gap-2">
      <Button variant="outlined" loading={write.isPending} disabled={draft.busy || !!conflictId || !valid}
        onClick={() => save(false)}>Сохранить</Button>
      {(!saved || saved.status === 'draft' || saved.status === 'returned') &&
        <Button loading={write.isPending} disabled={draft.busy || !!conflictId || !valid || !lines.length || hours === ''}
          onClick={() => save(true)}>Подать на приёмку</Button>}
    </div>;

  return <Card title={`Вне проекта · ${formatDatePrecise(day)}`} actions={actions}>
    <Select label="Смена" value={shift} onValueChange={value => onShift(value === 'night' ? 'night' : 'day')}>
      <SelectItem value="day">Дневная</SelectItem><SelectItem value="night">Ночная</SelectItem>
    </Select>
    <StatusText tone={status === 'accepted' ? 'success' : status === 'returned' ? 'warning' : 'neutral'}>
      {reportStatuses[status]}
    </StatusText>
    {saved?.returnComment && <Banner tone="warning">{saved.returnComment}</Banner>}
    {closed && <Banner tone="info">
      Период компании закрыт. Исправление оформляет принимающий отдельной версией с указанием причины.
    </Banner>}
    {closed && hasChanges(draft) &&
      <Banner tone="warning">В форме остался несохранённый ввод.</Banner>}
    {!readOnly && status === 'submitted' && <Banner tone="info">
      Принимающий увидит изменения в журнале отчёта с пометкой «правка после подачи».
    </Banner>}
    {!readOnly && saved?.status === 'accepted' && <Banner tone="info">Сохранение изменений вернёт отчёт в приёмку.</Banner>}
    <fieldset disabled={draft.busy} className="grid min-w-0 gap-3">
      {lines.map(line => <div key={line.id} ref={target === line ? focused : undefined}>
        <Card title={line.description || line.workTypeName || 'Работа'}
          actions={!readOnly && <Button variant="text"
            onClick={() => update({ lines: lines.filter(item => item.id !== line.id) })}>Убрать строку</Button>}>
          {line.assignmentCancelled && <StatusText tone="warning">Задание отменено</StatusText>}
          {readOnly ? line.workTypeId && <p>{line.volume == null ? 'Без объёма' : [line.volume, line.unitName].filter(value => value != null).join(' ')}</p> : <>
            <NonProjectWorkChoice value={line} original={originalWork(line)} onChange={work => {
              const sameUnit = (work.workTypeId ?? null) === (line.workTypeId ?? null) &&
                (work.unitId ?? null) === (line.unitId ?? null);
              changeLine(line.id, { ...work, volume: sameUnit ? line.volume : null });
            }} />
            {detached.has(line.id) && <StatusText tone="warning">
              После сохранения работа потеряет связь с заданием.
            </StatusText>}
            {line.workTypeId && <TextField type="number" step="0.0001" min="0.0001"
              label={line.unitName ? `Объём (необязательно), ${line.unitName}` : 'Объём (необязательно)'}
              value={line.volume ?? ''} onChange={event => changeLine(line.id,
                { volume: event.target.value ? Number(event.target.value) : null })} />}
          </>}
        </Card>
      </div>)}
      {!readOnly && <>
        <Button variant="tonal" onClick={() => update({ lines: [...lines, { id: newUuid(), description: '' }] })}>Добавить свою работу</Button>
        <TextField type="number" step="0.01" min="0" max="24" label="Часы за смену" value={hours}
          onChange={event => update({ hours: event.target.value })} />
      </>}
      {readOnly && <p>Часы за смену · {hours}</p>}
    </fieldset>
    {problem && <Banner tone="error">{problem}</Banner>}
    {conflictId && <Button variant="outlined" loading={compare.isPending}
      onClick={() => compare.mutate(conflictId)}>Перечитать и сравнить</Button>}
    {compare.isError && <Banner tone="error">{apiError(compare.error, 'Не удалось перечитать отчёт.')}</Banner>}
    {conflictId && compare.data && !closed && <ReportComparison key={compare.data.version} remote={compare.data} base={saved} day={day} shift={shift}
      compareAll={draft.compareAll} lines={outgoing} hours={hours} onKeepShift={() => {
        // У перенесённого отчёта остаются его id и строки. Запись новой смены
        // потребует отдельного сохранения и обычной проверки занятого ключа.
        update({ ...draftOf(), lines: outgoing.map(line => ({ ...line, id: newUuid() })), hours,
          problem: undefined, conflictId: undefined, compareAll: undefined, operation: undefined,
          message: 'Ввод оставлен на исходной смене. Проверьте строки перед сохранением нового отчёта.' });
        compare.reset();
        void cache.invalidateQueries({ queryKey: NON_PROJECT_KEY });
      }} onApply={(merged, nextHours) => {
        const fresh = compare.data;
        if (!fresh) return;
        update({ ...draftOf(fresh), lines: merged, hours: nextHours, repair: fresh.status === 'accepted',
          problem: undefined, conflictId: undefined, compareAll: undefined, operation: undefined });
        compare.reset();
      }} />}
    {message && <Banner tone="info">{message}</Banner>}
  </Card>;
}
