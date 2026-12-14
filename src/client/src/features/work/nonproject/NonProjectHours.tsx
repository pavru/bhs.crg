import type { SummaryEmployeeHours } from '@/shared/api/workSummary';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';

const site: DataGridColumn<SummaryEmployeeHours> = { key: 'constructionHours', label: 'По стройкам, ч', cell: row => row.constructionHours };
const columns: DataGridColumn<SummaryEmployeeHours>[] = [
  { key: 'employeeName', label: 'Сотрудник', rowHeader: true, cell: row => row.employeeName }, site,
  { key: 'nonProjectHours', label: 'Вне проекта, ч', cell: row => row.nonProjectHours },
  { key: 'totalHours', label: 'Всего, ч', cell: row => row.totalHours },
];

export function NonProjectHours({ rows, filtered }: { rows: SummaryEmployeeHours[]; filtered: boolean }) {
  return <section aria-label="Принятые часы" className="space-y-2">
    <h2 className="text-title-large">Принятые часы</h2>
    <DataGrid rows={rows} rowKey={row => row.employeeId} density="compact"
      columns={filtered ? [columns[0], { ...site, label: 'По стройке, ч' }] : columns} />
  </section>;
}
