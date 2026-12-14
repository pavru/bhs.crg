import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router';
import { NON_PROJECT_KEY, actOnNonProjectReport, useNonProjectReviewCard, useNonProjectReviewQueue, useNonProjectSnapshot,
  type NonProjectReport } from '@/shared/api/nonProjectWork';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { useGuardedLeave } from '@/shared/ui/NavigationGuard';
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

const emptyText = {
  queue: 'Нет внепроектных отчётов на приёмке.',
  closed: 'Нет внепроектных отчётов закрытого периода.',
  corrected: 'Нет внепроектных отчётов с исправлениями.',
};

function reportTitle(report: NonProjectReport) {
  return `${report.employeeName ?? report.employeeId} · ${formatDatePrecise(report.date)} · ${reportShifts[report.shift]}`;
}

export function NonProjectReview({ readOnly = false }: { readOnly?: boolean }) {
  const limit = 50;
  const [params, setParams] = useSearchParams();
  const [offset, setOffset] = useState(0);
  const leave = useGuardedLeave();
  const list = params.get('nonProjectList');
  const mode = list === 'closed' || list === 'corrected' ? list : 'queue';
  const query = useNonProjectReviewQueue(offset, limit, mode, !readOnly);
  const reportId = params.get('nonProjectReport') ?? '';
  const requested = Number(params.get('version'));
  const number = Number.isSafeInteger(requested) && requested > 0 && requested <= 2_147_483_647 ? requested : undefined;
  function reportParams(id?: string, version?: number) {
    const next = new URLSearchParams(params);
    next.set('tab', 'nonproject');
    if (id) next.set('nonProjectReport', id); else next.delete('nonProjectReport');
    if (readOnly && !id) {
      next.delete('tab');
      next.delete('nonProjectList');
    }
    if (id && version) next.set('version', String(version)); else next.delete('version');
    return next;
  }
  function showReport(id?: string, version?: number) {
    leave(() => setParams(reportParams(id, version)));
  }
  function goTo(next: number) {
    leave(() => {
      if (reportId) setParams(reportParams());
      setOffset(next);
    });
  }

  const detail = reportId ? <ReviewReport key={`${reportId}/${number ?? 'current'}`} id={reportId} number={number} readOnly={readOnly}
    close={() => showReport()} selectVersion={version => showReport(reportId, version)} /> : null;
  if (readOnly) return detail;
  const rows = query.data?.items ?? [];
  const cards = rows.map(report => reportId === report.id ? detail :
    <Card key={report.id} title={reportTitle(report)} actions={
      <Button variant="tonal" aria-expanded={false} onClick={() => showReport(report.id)}>Открыть отчёт</Button>
    }><ReviewMarks report={report} /></Card>);
  if (detail && !rows.some(report => report.id === reportId)) cards.unshift(detail);

  return <section aria-label="Приёмка внепроектных отчётов" className="grid gap-3">
    <Select label="Отчёты" value={mode} onValueChange={value => {
      const next = reportParams();
      if (value === 'queue') next.delete('nonProjectList'); else next.set('nonProjectList', value);
      leave(() => {
        setParams(next);
        setOffset(0);
      });
    }}>
      <SelectItem value="queue">На приёмке</SelectItem>
      <SelectItem value="closed">Закрытый период</SelectItem>
      <SelectItem value="corrected">С исправлениями</SelectItem>
    </Select>
    {query.isError && <Banner tone="error">{apiError(query.error, 'Не удалось загрузить очередь.')}</Banner>}
    {cards}
    {query.data && !rows.length && !detail && <p>{offset ? 'На этой странице больше нет отчётов.' : emptyText[mode]}</p>}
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

function ReviewReport({ id, number, readOnly, close, selectVersion }: {
  id: string; number?: number; readOnly: boolean; close: () => void;
  selectVersion: (number: number | undefined) => void;
}) {
  const [returningFrom, setReturningFrom] = useState<string>();
  const [comment, setComment] = useState('');
  const [correction, edit] = useState<NonProjectReport>();
  const card = useNonProjectReviewCard(id);
  const historical = number !== undefined && !!card.data && number !== (card.data.report.currentVersion ?? 1);
  const snapshot = useNonProjectSnapshot(id, historical ? number : undefined);
  const cache = useQueryClient();
  const decision = useMutation({
    mutationFn: ({ action, report }: { action: 'accept' | 'return'; report: NonProjectReport }) =>
      actOnNonProjectReport(report.id, report.version, action, newUuid(), comment),
    onSuccess: async () => {
      setReturningFrom(undefined);
      setComment('');
      await cache.invalidateQueries({ queryKey: NON_PROJECT_KEY });
      await cache.invalidateQueries({ queryKey: ['work', 'summary'] });
    },
  });
  const reread = useMutation({
    mutationFn: async () => {
      const { data } = await card.refetch({ throwOnError: true });
      setReturningFrom(version => version === undefined ? undefined : data?.report.version);
      decision.reset();
    },
  });
  if (!readOnly && correction) return <NonProjectCorrection report={correction} title={reportTitle(correction)} close={() => edit(undefined)} />;
  const collapse = <Button variant="text" aria-expanded={readOnly ? undefined : true} onClick={close}>
    {readOnly ? 'К отчётам' : 'Свернуть отчёт'}
  </Button>;
  if (card.isPending || (!card.isFetchedAfterMount && card.isFetching)) return <Card title="Отчёт" actions={collapse}>
    <p role="status">Загрузка отчёта…</p>
  </Card>;
  if (card.isError || !card.data) return <Card title="Отчёт" actions={collapse}>
    <Banner tone="error" actions={[{ label: 'Перечитать', onClick: () => reread.mutate(), loading: reread.isPending }]}>
      {apiError(card.error, 'Не удалось загрузить отчёт.')}
    </Banner>
  </Card>;
  const { report, history } = card.data;
  const currentVersion = report.currentVersion ?? 1;
  const shown = historical ? snapshot.data : report;
  const canDecide = !readOnly && !historical;
  const returning = returningFrom !== undefined;
  const decisionStatus = (decision.error as { response?: { status?: number } } | null)?.response?.status;
  const staleDecision = decisionStatus === 409 || (returning && returningFrom !== report.version);
  const decisionBlocked = staleDecision || reread.isPending;
  return <Card title={reportTitle(report)} actions={
    <div className="flex flex-wrap justify-end gap-2">
      {collapse}
      {canDecide && report.periodClosed && report.status !== 'draft' &&
        <Button onClick={() => edit(report)}>Исправить отчёт</Button>}
      {canDecide && report.status === 'submitted' && !report.periodClosed && (returning ? <>
        <Button disabled={decisionBlocked || !comment.trim()} loading={decision.isPending}
          onClick={() => decision.mutate({ action: 'return', report })}>Вернуть отчёт</Button>
        <Button variant="text" disabled={reread.isPending} onClick={() => setReturningFrom(undefined)}>Отмена</Button>
      </> : <>
        <Button disabled={decisionBlocked || report.hours == null} loading={decision.isPending}
          onClick={() => decision.mutate({ action: 'accept', report })}>Принять отчёт</Button>
        <Button variant="outlined" disabled={decisionBlocked || decision.isPending} onClick={() => setReturningFrom(report.version)}>Вернуть</Button>
      </>)}
    </div>
  }>
    <ReportVersionBar currentVersion={currentVersion} versions={history.items}
      viewedVersion={number ?? currentVersion} atClosingVersion={history.atClosingVersion} onChange={selectVersion} />
    {historical && snapshot.isPending && <p role="status">Загрузка версии…</p>}
    {historical && snapshot.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void snapshot.refetch() }]}>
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
    {canDecide && returning && <TextField label="Что исправить" value={comment} onChange={event => setComment(event.target.value)} />}
    {canDecide && (decision.isError || staleDecision) && <Banner tone={staleDecision ? 'warning' : 'error'}
      actions={staleDecision ? [{ label: 'Перечитать отчёт', onClick: () => reread.mutate(), loading: reread.isPending }] : undefined}>
      {decision.isError ? apiError(decision.error, 'Не удалось сохранить решение.') : 'Отчёт изменился. Перечитайте его перед решением.'}
    </Banner>}
  </Card>;
}
