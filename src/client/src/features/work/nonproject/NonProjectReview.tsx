import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { NON_PROJECT_KEY, actOnNonProjectReport, useNonProjectReviewQueue, type NonProjectReport } from '@/shared/api/nonProjectWork';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ChevronLeft, ChevronRight } from '@/shared/ui/icons';
import { TextField } from '@/shared/ui/TextField';
import { StatusText } from '@/shared/ui/StatusText';
import { newUuid } from '@/shared/utils/localId';
import { apiError } from '@/shared/utils/apiError';
import { reportShifts } from '../entry/reportPresentation';

export function NonProjectReview() {
  const limit = 50;
  const [offset, setOffset] = useState(0);
  const query = useNonProjectReviewQueue(offset, limit);
  const [reportId, open] = useState('');
  function goTo(next: number) {
    open('');
    setOffset(next);
  }
  return <section aria-label="Приёмка внепроектных отчётов" className="grid gap-3">
    {query.isError && <Banner tone="error">{apiError(query.error, 'Не удалось загрузить очередь.')}</Banner>}
    {query.data?.items.map(report => <Card key={report.id}
      title={`${report.employeeName ?? report.employeeId} · ${formatDatePrecise(report.date)} · ${reportShifts[report.shift]}`}>
      <Button variant="tonal" aria-expanded={reportId === report.id}
        onClick={() => open(reportId === report.id ? '' : report.id)}>Открыть отчёт</Button>
      {reportId === report.id && <ReviewReport report={report} />}
    </Card>)}
    {query.data && !query.data.items.length && <p>{offset ? 'На этой странице больше нет отчётов.' :
      'Нет внепроектных отчётов на приёмке.'}</p>}
    {(offset > 0 || query.data?.more) && <div className="flex gap-2" aria-label="Страницы очереди">
      <IconButton icon={ChevronLeft} label="Предыдущая страница" disabled={!offset} onClick={() => goTo(offset - limit)} />
      <IconButton icon={ChevronRight} label="Следующая страница" disabled={!query.data?.more} onClick={() => goTo(offset + limit)} />
    </div>}
  </section>;
}

function ReviewReport({ report }: { report: NonProjectReport }) {
  const [returning, setReturning] = useState(false);
  const [comment, setComment] = useState('');
  const cache = useQueryClient();
  const decision = useMutation({
    mutationFn: (action: 'accept' | 'return') =>
      actOnNonProjectReport(report.id, report.version, action, newUuid(), comment),
    onSuccess: async () => {
      await cache.invalidateQueries({ queryKey: NON_PROJECT_KEY });
      await cache.invalidateQueries({ queryKey: ['work', 'summary'] });
    },
  });
  return <div className="grid gap-2">
    {report.lines.map(line => <Card key={line.id} title={line.description || line.workTypeName || 'Работа'}>
      {line.workTypeId && <p>Объём · {line.volume ?? 'без объёма'}</p>}
      {line.assignmentCancelled && <StatusText tone="warning">Задание отменено</StatusText>}
    </Card>)}
    <p>Часы за смену · {report.hours ?? 'не указаны'}</p>
    {returning && <TextField label="Что исправить" value={comment} onChange={event => setComment(event.target.value)} />}
    {decision.isError && <Banner tone="error">{apiError(decision.error, 'Не удалось сохранить решение.')}</Banner>}
    <div className="flex flex-wrap gap-2">
      {returning ? <>
        <Button disabled={!comment.trim()} loading={decision.isPending} onClick={() => decision.mutate('return')}>Вернуть отчёт</Button>
        <Button variant="text" onClick={() => setReturning(false)}>Отмена</Button>
      </> : <>
        <Button disabled={report.hours == null} loading={decision.isPending} onClick={() => decision.mutate('accept')}>Принять отчёт</Button>
        <Button variant="outlined" onClick={() => setReturning(true)}>Вернуть</Button>
      </>}
    </div>
  </div>;
}
