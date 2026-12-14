import { useRef, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { NON_PROJECT_KEY, correctNonProjectReport, readNonProjectReport, sameNonProjectLine, type NonProjectLine,
  type NonProjectReport } from '@/shared/api/nonProjectWork';
import { readReviewJournal } from '@/shared/api/workReview';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Checkbox } from '@/shared/ui/Checkbox';
import { LeaveGuard } from '@/shared/ui/LeaveGuard';
import { useGuardedLeave } from '@/shared/ui/NavigationGuard';
import { StatusText } from '@/shared/ui/StatusText';
import { TextAreaField } from '@/shared/ui/TextAreaField';
import { TextField } from '@/shared/ui/TextField';
import { apiError } from '@/shared/utils/apiError';
import { newUuid } from '@/shared/utils/localId';
import { NonProjectWorkChoice, type WorkInput } from './NonProjectWorkChoice';
import { ReportComparison } from './ReportComparison';
import { ReportJournal } from '../review/ReportJournal';

function workMatches(work: WorkInput, line: NonProjectLine) {
  return (work.workTypeId ?? null) === (line.workTypeId ?? null) &&
    (work.workTypeId ? work.unitId === line.unitId : work.description?.trim() === line.description?.trim());
}

export function NonProjectCorrection({ report, title, close }: {
  report: NonProjectReport; title: string; close: () => void;
}) {
  const [base, setBase] = useState(report);
  const [lines, setLines] = useState(report.lines);
  const [hours, setHours] = useState(report.hours == null ? '' : String(report.hours));
  const [note, setNote] = useState(report.note ?? '');
  const [reason, setReason] = useState('');
  const [review, setReview] = useState(false);
  const [takeNote, setTakeNote] = useState(false);
  const leave = useGuardedLeave();
  const cache = useQueryClient();
  const attempt = useRef<{ key: string; id: string }>(null);

  const changed = hours !== (base.hours == null ? '' : String(base.hours)) || note !== (base.note ?? '') ||
    lines.length !== base.lines.length || lines.some((line, index) =>
      line.id !== base.lines[index]?.id || !sameNonProjectLine(line, base.lines[index]));
  const validHours = hours === '' ? base.status !== 'accepted'
    : Number.isFinite(Number(hours)) && Number(hours) >= 0 && Number(hours) <= 24;
  const valid = validHours && lines.every(line => line.workTypeId || line.description?.trim());

  async function openCurrent() {
    await Promise.all([
      cache.invalidateQueries({ queryKey: NON_PROJECT_KEY }),
      cache.invalidateQueries({ queryKey: ['work', 'summary'] }),
    ]);
    close();
  }

  const read = useMutation({
    mutationFn: async (verify: boolean) => {
      const journal = verify ? await readReviewJournal(report.id, undefined, true) : undefined;
      const current = await readNonProjectReport(report.id);
      const changeId = attempt.current?.id;
      const recorded = !!changeId && journal?.some(entry => entry.kind === 'corrected' && entry.changeId === changeId) === true;
      return { current, journal, recorded };
    },
  });
  const write = useMutation({
    mutationFn: () => {
      const body = { date: base.date, shift: base.shift, hours: hours === '' ? null : Number(hours), note, lines };
      const key = JSON.stringify([base.version, body, reason.trim()]);
      if (attempt.current?.key !== key) attempt.current = { key, id: newUuid() };
      return correctNonProjectReport(base.id, base.version, { ...body, changeId: attempt.current.id }, reason.trim());
    },
    onSuccess: openCurrent,
  });
  const busy = read.isPending || write.isPending;
  const remote = read.data?.current;
  const response = (write.error as { response?: { status?: number; data?: { code?: string } } } | null)?.response;
  const status = response?.status;
  const conflict = status === 409 || response?.data?.code === 'assignment-cancelled';
  const unavailable = status === 403 || status === 404 || status === 501;
  const unknown = write.isError && (status === undefined || status >= 500) && !unavailable;
  const recorded = read.data?.recorded === true;
  const retry = unknown && !recorded && remote?.periodClosed && remote.version === base.version;
  const disabled = busy || conflict || unavailable || unknown || !!remote;
  const originalById = new Map(base.lines.map(line => [line.id, line]));
  const remoteNote = remote?.note ?? '';
  const noteConflict = !!remote && note !== (base.note ?? '') && remoteNote !== (base.note ?? '') && note !== remoteNote;

  function reread() {
    setTakeNote(false);
    read.mutate(unknown);
  }

  function patchLine(id: string, patch: Partial<NonProjectLine>) {
    setLines(current => current.map(line => line.id === id ? { ...line, ...patch } : line));
  }

  return <Card title={title}>
    <div className="grid gap-3">
      {remote?.periodClosed !== false && <StatusText>Период закрыт · версия {base.currentVersion}</StatusText>}
      {write.isError && !recorded && <Banner tone={unknown ? 'warning' : 'error'}>
        {unknown ? 'Ответ на запись не получен. Проверьте действующую версию и журнал.'
          : apiError(write.error, 'Не удалось сохранить исправление. Ввод сохранён в форме.')}
      </Banner>}
      {(conflict || unknown) && !remote && <Button variant="outlined" loading={read.isPending} onClick={reread}>
        {unknown ? 'Проверить версию и журнал' : 'Перечитать и сверить'}
      </Button>}
      {read.isError && <Banner tone="error">{apiError(read.error, 'Не удалось перечитать отчёт.')}</Banner>}
      {read.data?.journal && remote && <ReportJournal id={remote.id} nonProjectVersion={remote.version} entries={read.data.journal} />}
      {recorded && <Banner tone="info" actions={[{ label: 'Открыть действующую версию', onClick: () => void openCurrent() }]}>
        Исправление записано. Сейчас действует версия {remote?.currentVersion}.
      </Banner>}
      {retry && <Banner tone="info" actions={[{ label: 'Повторить отправку', onClick: () => {
        read.reset();
        write.mutate();
      } }]}>Версия {remote.currentVersion} по-прежнему действующая.</Banner>}
      {remote && !recorded && !remote.periodClosed && <Banner tone="warning">Период открыт. Введённые данные остались в форме.</Banner>}
      {remote?.periodClosed && !recorded && !retry && <>
        {noteConflict && <Checkbox label="Взять примечание из формы" checked={takeNote} onChange={setTakeNote}
          description={'На сервере · ' + (remoteNote || 'без примечания')} />}
        <ReportComparison key={remote.version} remote={remote} base={base} day={base.date} shift={base.shift}
          lines={lines} hours={hours} correction onReread={reread} onApply={(merged, nextHours) => {
            if (noteConflict ? !takeNote : note === (base.note ?? '')) setNote(remoteNote);
            setBase(remote);
            setLines(merged);
            setHours(nextHours);
            setReview(false);
            read.reset();
            write.reset();
          }} />
      </>}
      <fieldset disabled={disabled} className="grid min-w-0 gap-3">
        {review ? <>
          <Card title="Проверка изменений">
            <p>Часы за смену · {hours}</p>
            {note && <p>{note}</p>}
            {lines.map(line => <p key={line.id}>
              {[line.workTypeName || line.description || 'Работа', line.volume, line.unitName, line.comment]
                .filter(value => value != null && value !== '').join(' · ')}
            </p>)}
          </Card>
          <TextAreaField label="Причина исправления" value={reason} rows={3} required maxLength={1000}
            onChange={event => setReason(event.target.value)} />
        </> : <>
          <TextField type="number" label="Часы за смену" min={0} max={24} step={0.01} value={hours}
            onChange={event => setHours(event.target.value)} />
          <TextAreaField label="Примечание к отчёту" value={note} rows={2} onChange={event => setNote(event.target.value)} />
          {lines.map(line => {
            const original = originalById.get(line.id);
            return <Card key={line.id} title={line.workTypeName || line.description || 'Работа'} actions={
              <Button variant="text" onClick={() => setLines(current => current.filter(item => item.id !== line.id))}>
                Убрать строку
              </Button>
            }>
              <NonProjectWorkChoice value={line} original={original} onChange={work => {
                const linked = original && workMatches(work, original);
                patchLine(line.id, { ...work, volume: workMatches(work, line) ? line.volume : null,
                  dailyAssignmentId: linked ? original.dailyAssignmentId : null,
                  assignmentCancelled: linked && original.assignmentCancelled });
              }} />
              {line.assignmentCancelled && <StatusText tone="warning">Задание отменено</StatusText>}
              {original?.dailyAssignmentId && !line.dailyAssignmentId &&
                <StatusText tone="warning">После сохранения работа потеряет связь с заданием.</StatusText>}
              {line.workTypeId && <TextField type="number" step="0.0001" min="0.0001"
                label={line.unitName ? `Объём (необязательно), ${line.unitName}` : 'Объём (необязательно)'}
                value={line.volume ?? ''} onChange={event => patchLine(line.id,
                  { volume: event.target.value ? Number(event.target.value) : null })} />}
              <TextField label="Комментарий к строке" value={line.comment ?? ''}
                onChange={event => patchLine(line.id, { comment: event.target.value })} />
            </Card>;
          })}
          <Button variant="tonal" onClick={() => setLines(current => [...current, { id: newUuid(), description: '' }])}>
            Добавить свою работу
          </Button>
        </>}
      </fieldset>
      <div className="flex flex-wrap justify-end gap-2">
        <Button variant="text" disabled={busy} onClick={() => leave(close)}>Отмена</Button>
        {review ? <>
          <Button variant="outlined" disabled={disabled} onClick={() => setReview(false)}>Назад к полям</Button>
          <Button loading={write.isPending} disabled={disabled || !changed || !valid || !reason.trim()}
            onClick={() => write.mutate()}>Сохранить новой версией</Button>
        </> : <Button disabled={disabled || !changed || !valid} onClick={() => setReview(true)}>Проверить изменения</Button>}
      </div>
    </div>
    <LeaveGuard active={changed || !!reason || busy} saving={busy} message="Введённые изменения и причина исправления не сохранены." />
  </Card>;
}
