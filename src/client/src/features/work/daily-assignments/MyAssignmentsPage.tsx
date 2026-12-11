import { useState } from 'react';
import { useSearchParams } from 'react-router';
import { useOwnDailyAssignments } from '@/shared/api/dailyAssignments';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { DateField } from '@/shared/ui/DateField';
import { EmptyState } from '@/shared/ui/EmptyState';
import { Icon } from '@/shared/ui/Icon';
import { Apartment, Assignment } from '@/shared/ui/icons';
import { PageHeader } from '@/shared/ui/PageHeader';
import { apiError } from '@/shared/utils/apiError';
import { AssignmentRows } from './AssignmentRows';
import { AssignmentFact } from './AssignmentFact';

export function MyAssignmentsPage() {
  const [params, setParams] = useSearchParams();
  const date = params.get('date') ?? '';
  const query = useOwnDailyAssignments(date);
  const [focused, setFocused] = useState<string>();
  function showDay(value: string) {
    setFocused(undefined);
    setParams(previous => {
      const next = new URLSearchParams(previous);
      if (value) next.set('date', value);
      else next.delete('date');
      return next;
    });
  }

  const reason = query.data?.reason;
  const restriction = reason === 'not-linked' ? 'Учётная запись не связана с сотрудником. Обратитесь к администратору.'
    : reason === 'directory-missing' ? 'Справочник сотрудников не заведён.' : null;
  return <div className="h-full min-w-0 overflow-auto px-4 py-4 md:px-6">
    <div className="mx-auto grid max-w-3xl gap-4">
      <PageHeader title="Мои задания" />
      <div className="flex flex-wrap items-end gap-2">
        <Button variant={date ? 'outlined' : 'tonal'} aria-pressed={!date} onClick={() => showDay('')}>Сегодня</Button>
        <div className="w-44"><DateField label="Выбрать дату" density="dense" value={date} onChange={showDay} /></div>
      </div>
      {query.isError ? <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void query.refetch() }]}>
        {apiError(query.error, 'Не удалось загрузить задания.')}
      </Banner> : query.isPending ? <p role="status" className="text-body-medium">Загружаем задания…</p>
        : restriction ? <Banner tone="info">{restriction}</Banner>
          : query.data.items.length ? query.data.items.map(site => <Card key={site.constructionId} icon={Apartment}
            title={<span className="flex flex-wrap items-baseline gap-x-3">
              <span>{site.name}</span><span className="text-label-medium text-on-surface-variant">{formatDatePrecise(site.date)}</span>
            </span>} flush>
            {site.employees.some(employee => employee.items.some(row => !row.isExtra))
              && <AssignmentRows rows={site.employees.flatMap(employee => employee.items).filter(row => !row.isExtra)} />}
            {site.employees.flatMap(employee => employee.items).filter(row => row.isExtra && row.id).map(row =>
              focused === row.id ? <AssignmentFact key={row.id} site={site} row={row} close={() => setFocused(undefined)} />
                : <Card key={row.id} title={row.name} actions={<Button variant="tonal" onClick={() => setFocused(row.id!)}>В отчёт</Button>}>
                  <p>{row.sectionId ? row.sectionName ?? 'Раздел недоступен' : 'По стройке в целом'}</p>
                  {row.plannedVolume != null && <p>На день · {row.plannedVolume} {row.unitName}</p>}
                </Card>)}
          </Card>) : <EmptyState icon={<Icon icon={Assignment} size={24} />} title="На эту дату заданий нет" />}
    </div>
  </div>;
}
