import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { NON_PROJECT_KEY, actOnNonProjectReport, useNonProjectReviewQueue, useNonProjectSnapshot, useNonProjectVersions,
  type NonProjectReport } from '@/shared/api/nonProjectWork';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ChevronLeft, ChevronRight } from '@/shared/ui/icons';
import { TextField } from '@/shared/ui/TextField';
import { Select, SelectItem } from '@/shared/ui/Select';
import { NonProjectCorrection } from './NonProjectCorrection';
import { StatusText } from '@/shared/ui/StatusText';
import { newUuid } from '@/shared/utils/localId';
import { apiError } from '@/shared/utils/apiError';
import { reviewMarkStyle } from '../review/reviewMarks';
import { ReportJournal } from '../review/ReportJournal';
import { ReportVersionBar } from '../review/ReportVersionBar';
import { reportShifts } from '../entry/reportPresentation';

export function NonProjectReview() {
  const limit = 50;
  const [offset, setOffset] = useState(0);
  const [closedPeriod, showClosed] = useState(false);
  const query = useNonProjectReviewQueue(offset, limit, closedPeriod);
  const [reportId, open] = useState('');
  const [correction, edit] = useState<{ report: NonProjectReport; title: string }>();
  function goTo(next: number) {
    open('');
    setOffset(next);
  }
  if (correction) return <NonProjectCorrection {...correction} close={() => edit(undefined)} />;
  return <section aria-label="Приёмка внепроектных отчётов" className="grid gap-3">
    <Select label="Отчёты" value={closedPeriod ? 'closed' : 'queue'} onValueChange={value => {
      showClosed(value === 'closed');
      goTo(0);
    }}>
      <SelectItem value="queue">На приёмке</SelectItem>
      <SelectItem value="closed">Закрытый период</SelectItem>
    </Select>
    {query.isError && <Banner tone="error">{apiError(query.error, 'Не удалось загрузить очередь.')}</Banner>}
    {query.data?.items.map(report => {
      const title = `${report.employeeName ?? report.employeeId} · ${formatDatePrecise(report.date)} · ${reportShifts[report.shift]}`;
      return reportId === report.id
        ? <ReviewReport key={report.id} report={report} title={title} close={() => open('')}
          canDecide={!closedPeriod && !report.periodClosed}
          correct={closedPeriod && report.periodClosed ? () => edit({ report, title }) : undefined} />
        : <Card key={report.id} title={title} actions={
          <Button variant="tonal" aria-expanded={false} onClick={() => open(report.id)}>Открыть отчёт</Button>
        }><ReviewMarks report={report} /></Card>;
    })}
    {query.data && !query.data.items.length && <p>{offset ? 'На этой странице больше нет отчётов.' :
      closedPeriod ? 'Нет внепроектных отчётов закрытого периода.' : 'Нет внепроектных отчётов на приёмке.'}</p>}
    {(offset > 0 || query.data?.more) && <div className="flex gap-2" aria-label="Страницы очереди">
      <IconButton icon={ChevronLeft} label="Предыдущая страница" disabled={!offset} onClick={() => goTo(offset - limit)} />
      <IconButton icon={ChevronRight} label="Следующая страница" disabled={!query.data?.more} onClick={() => goTo(offset + limit)} />
    </div>}
  </section>;
}

function ReviewMarks({ report }: { report: NonProjectReport }) {
  return report.marks?.map(mark =>
    <StatusText key={mark.code} {...reviewMarkStyle(mark.code)}>{mark.text}</StatusText>);
}

function ReviewReport({ report, title, close, canDecide, correct }: {
  report: NonProjectReport; title: string; close: () => void; canDecide: boolean; correct?: () => void;
}) {
  const [returning, setReturning] = useState(false);
  const [comment, setComment] = useState('');
  const [number, selectVersion] = useState<number>();
  const currentVersion = report.currentVersion ?? 1;
  const versions = useNonProjectVersions(report.id, currentVersion);
  const snapshot = useNonProjectSnapshot(report.id, number);
  const shown = number === undefined ? report : snapshot.data;
  const cache = useQueryClient();
  const decision = useMutation({
    mutationFn: (action: 'accept' | 'return') =>
      actOnNonProjectReport(report.id, report.version, action, newUuid(), comment),
    onSuccess: async () => {
      await cache.invalidateQueries({ queryKey: NON_PROJECT_KEY });
      await cache.invalidateQueries({ queryKey: ['work', 'summary'] });
    },
  });
  return <Card title={title} actions={
    <div className="flex flex-wrap justify-end gap-2">
      <Button variant="text" aria-expanded onClick={close}>Свернуть отчёт</Button>
      {correct && number === undefined && <Button onClick={correct}>Исправить отчёт</Button>}
      {canDecide && number === undefined && (returning ? <>
        <Button disabled={!comment.trim()} loading={decision.isPending} onClick={() => decision.mutate('return')}>Вернуть отчёт</Button>
        <Button variant="text" onClick={() => setReturning(false)}>Отмена</Button>
      </> : <>
        <Button disabled={report.hours == null} loading={decision.isPending} onClick={() => decision.mutate('accept')}>Принять отчёт</Button>
        <Button variant="outlined" onClick={() => setReturning(true)}>Вернуть</Button>
      </>)}
    </div>
  }>
    {versions.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void versions.refetch() }]}>
      {apiError(versions.error, 'Не удалось загрузить версии отчёта.')}
    </Banner>}
    <ReportVersionBar currentVersion={currentVersion} versions={versions.data?.items ?? []}
      viewedVersion={number ?? currentVersion} atClosingVersion={versions.data?.atClosingVersion ?? null}
      onChange={selectVersion} />
    {number !== undefined && snapshot.isPending && <p role="status">Загрузка версии…</p>}
    {snapshot.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void snapshot.refetch() }]}>
      {apiError(snapshot.error, 'Не удалось открыть версию отчёта.')}
    </Banner>}
    {shown && <>
      <ReviewMarks report={shown} />
      {shown.periodClosed && <StatusText>Период закрыт · версия {shown.currentVersion}</StatusText>}
      {shown.lines.map((line, index) => <Card key={line.id} title={line.description || line.workTypeName || 'Работа'}>
        <p className="text-label-medium">Строка {index + 1}</p>
        {line.workTypeId && <p>Объём · {line.volume == null ? 'без объёма' : [line.volume, line.unitName].filter(value => value != null).join(' ')}</p>}
        {line.comment && <p>{line.comment}</p>}
        {line.assignmentCancelled && <StatusText tone="warning">Задание отменено</StatusText>}
      </Card>)}
      <p>Часы за смену · {shown.hours ?? 'не указаны'}</p>
      {shown.note && <p className="whitespace-pre-wrap">{shown.note}</p>}
    </>}
    <ReportJournal id={report.id} nonProjectVersion={report.version} />
    {returning && <TextField label="Что исправить" value={comment} onChange={event => setComment(event.target.value)} />}
    {decision.isError && <Banner tone="error">{apiError(decision.error, 'Не удалось сохранить решение.')}</Banner>}
  </Card>;
}
