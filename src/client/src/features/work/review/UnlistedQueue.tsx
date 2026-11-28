import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useUnlistedQueue, type UnlistedHeader } from '@/shared/api/workUnlisted';
import { formatDate, formatNumber } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { IconButton } from '@/shared/ui/Button';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { EmptyState } from '@/shared/ui/EmptyState';
import { Icon } from '@/shared/ui/Icon';
import { Assignment, ChevronLeft, ChevronRight } from '@/shared/ui/icons';
import { apiError } from '@/shared/utils/apiError';

const columns: DataGridColumn<UnlistedHeader>[] = [
  { key: 'name', label: 'Название объекта', rowHeader: true, wrap: true, cell: row => row.unlistedSiteName },
  { key: 'employee', label: 'Сотрудник', wrap: true, cell: row => row.employeeName ?? 'Сотрудник недоступен' },
  { key: 'shift', label: 'Дата смены', cell: row => `${formatDate(row.date)} · ${row.shift === 'night' ? 'ночь' : 'день'}` },
  { key: 'hours', label: 'Часы', align: 'right', cell: row => row.hours == null ? '—' : formatNumber(row.hours) },
];

export function UnlistedQueue() {
  const [offset, setOffset] = useState(0);
  const query = useUnlistedQueue(offset);
  const navigate = useNavigate();
  const route = (row: UnlistedHeader) => `/work-review/unlisted/${encodeURIComponent(row.id)}`;
  if (query.isError) return <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void query.refetch() }]}>
    {apiError(query.error, 'Не удалось загрузить отчёты без стройки.')}
  </Banner>;
  if (!query.data) return <p role="status" className="text-body-medium">Загрузка отчётов без стройки…</p>;
  const { items, more, limit } = query.data;
  return <>
    {items.length > 0 ? <DataGrid columns={columns} rows={items} rowKey={row => row.id} onRowOpen={row => navigate(route(row))}
      rowLink={row => ({ to: route(row), label: `Открыть отчёт · ${row.unlistedSiteName}` })} />
      : <EmptyState icon={<Icon icon={Assignment} size={24} />} title="На этой странице нет отчётов без стройки" />}
    {(offset > 0 || more) && <div className="flex justify-end gap-2" aria-label="Страницы очереди">
      <IconButton icon={ChevronLeft} label="Предыдущая страница" disabled={offset === 0}
        onClick={() => setOffset(Math.max(0, offset - limit))} />
      <IconButton icon={ChevronRight} label="Следующая страница" disabled={!more} onClick={() => setOffset(offset + limit)} />
    </div>}
  </>;
}
