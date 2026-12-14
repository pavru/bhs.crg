import { useState } from 'react';
import { useSearchParams } from 'react-router';
import { useOwnDailyAssignments, type AssignmentRow, type DailyAssignment } from '@/shared/api/dailyAssignments';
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
import { NonProjectMine } from '../nonproject/NonProjectMine';

const siteKey = (site: DailyAssignment) => `${site.constructionId}/${site.date}`;

export function MyAssignmentsPage() {
  const [params, setParams] = useSearchParams();
  const date = params.get('date') ?? '';
  const query = useOwnDailyAssignments(date);
  const [focused, setFocused] = useState<{ site: DailyAssignment; row: AssignmentRow }>();
  const sites = query.data?.items ?? [];
  const focusedSite = focused && siteKey(focused.site);
  const visibleSites = focused && !sites.some(site => siteKey(site) === focusedSite)
    ? [...sites, { ...focused.site, employees: [] }] : sites;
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
          : !visibleSites.length && <EmptyState icon={<Icon icon={Assignment} size={24} />} title="На эту дату нет заданий по стройкам" />}
      <NonProjectMine date={date} enabled={query.isSuccess && !restriction} />
      {visibleSites.map(site => {
        const rows = site.employees.flatMap(employee => employee.items);
        const ordinary = rows.filter(row => !row.isExtra);
        const extra = rows.filter(row => row.isExtra && row.id);
        const open = siteKey(site) === focusedSite ? focused?.row : undefined;
        // Пока карточка открыта, её черновик переживает обновление выдачи и отмену задания.
        const unavailable = open && !extra.some(row => row.id === open.id);
        const displayed = unavailable ? [...extra, open] : extra;
        return <Card key={siteKey(site)} icon={Apartment} title={<span className="flex flex-wrap items-baseline gap-x-3">
          <span>{site.name}</span><span className="text-label-medium text-on-surface-variant">{formatDatePrecise(site.date)}</span>
        </span>} flush>
          {!!ordinary.length && <AssignmentRows rows={ordinary} />}
          {displayed.map(row => open?.id === row.id
            ? <AssignmentFact key={row.id} site={site} row={row} unavailable={!!unavailable} close={() => setFocused(undefined)} />
            : <Card key={row.id} title={row.name} actions={<Button variant="tonal" onClick={() => setFocused({ site, row })}>В отчёт</Button>}>
              <p>{row.sectionId ? row.sectionName ?? 'Раздел недоступен' : 'По стройке в целом'}</p>
              {row.plannedVolume != null && <p>На день · {row.plannedVolume} {row.unitName}</p>}
            </Card>)}
        </Card>;
      })}
    </div>
  </div>;
}
