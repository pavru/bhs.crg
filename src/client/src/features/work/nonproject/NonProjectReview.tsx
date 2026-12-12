import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { NON_PROJECT_KEY, actOnNonProjectReport, useNonProjectReports, type NonProjectReport } from '@/shared/api/nonProjectWork';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { TextField } from '@/shared/ui/TextField';
import { newUuid } from '@/shared/utils/localId';
import { apiError } from '@/shared/utils/apiError';
import { reportShifts } from '../entry/reportPresentation';

export function NonProjectReview() {
  const query = useNonProjectReports(false);
  const [reportId, open] = useState('');
  return <section aria-label="Приёмка внепроектных отчётов" className="grid gap-3">
    {query.isError && <Banner tone="error">{apiError(query.error, 'Не удалось загрузить очередь.')}</Banner>}
    {query.data?.map(report => <Card key={report.id}
      title={`${report.employeeName ?? report.employeeId} · ${formatDatePrecise(report.date)} · ${reportShifts[report.shift]}`}>
      <Button variant="tonal" aria-expanded={reportId === report.id}
        onClick={() => open(reportId === report.id ? '' : report.id)}>Открыть отчёт</Button>
      {reportId === report.id && <ReviewReport report={report} />}
    </Card>)}
    {query.data && !query.data.length && <p>Нет внепроектных отчётов на приёмке.</p>}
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
      {line.assignmentCancelled && <p className="text-error">Задание отменено</p>}
    </Card>)}
    <p>Часы за смену · {report.hours ?? 'не указаны'}</p>
    {returning && <TextField label="Что исправить" value={comment} onChange={event => setComment(event.target.value)} />}
    {decision.isError && <Banner tone="error">{apiError(decision.error, 'Не удалось сохранить решение.')}</Banner>}
    <div className="flex flex-wrap gap-2">
      {returning ? <>
        <Button disabled={!comment.trim()} loading={decision.isPending} onClick={() => decision.mutate('return')}>Вернуть отчёт</Button>
        <Button variant="text" onClick={() => setReturning(false)}>Отмена</Button>
      </> : <>
        <Button loading={decision.isPending} onClick={() => decision.mutate('accept')}>Принять отчёт</Button>
        <Button variant="outlined" onClick={() => setReturning(true)}>Вернуть</Button>
      </>}
    </div>
  </div>;
}
