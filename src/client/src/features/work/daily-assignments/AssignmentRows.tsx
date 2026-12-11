import { formatQuantityUnit } from '@/shared/format/format';
import type { AssignmentRow, WorkBalance, WorkState } from '@/shared/api/dailyAssignments';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { Edit, Remove, Undo } from '@/shared/ui/icons';
import { RowActionsMenu } from '@/shared/ui/RowActionsMenu';
import { StatusText, type StatusTone } from '@/shared/ui/StatusText';

const rowStatus: Record<AssignmentRow['state'], [string, StatusTone]> = {
  assigned: ['Назначено', 'neutral'],
  pending: ['Личное на приёмке', 'warning'],
  completed: ['Дневное выполнено', 'success'],
  excluded: ['Снято на дату', 'quiet'],
};
const workStatus: Record<WorkState, [string, StatusTone]> = {
  assigned: ['Доступно к выполнению', 'primary'],
  pending: ['Объём на приёмке', 'warning'],
  completed: ['Общий объём выполнен', 'success'],
};

function WorkStatus({ state }: { state: WorkState }) {
  const [label, tone] = workStatus[state];
  return <StatusText tone={tone}>{label}</StatusText>;
}

function RowStatus({ row }: { row: AssignmentRow }) {
  const [label, tone] = row.isExtra && row.excluded ? ['Отменено', 'quiet'] as const : rowStatus[row.state];
  return <div className="grid gap-1">
    <div><StatusText tone={tone}>{label}</StatusText></div>
    {row.scheduleWorkState && <div><WorkStatus state={row.scheduleWorkState} /></div>}
  </div>;
}

const quantity = (value: number | null | undefined, unit: string | null | undefined) =>
  value == null ? '—' : formatQuantityUnit(value, unit ?? '· единица недоступна', 4);

const metrics = [
  { key: 'total', label: 'Общий объём' },
  { key: 'accepted', label: 'Принято' },
  { key: 'submitted', label: 'Подано' },
  { key: 'remaining', label: 'Остаток' },
  { key: 'available', label: 'Доступно' },
] as const;

const balanceColumns: DataGridColumn<WorkBalance>[] = [
  { key: 'name', label: 'Работа графика', rowHeader: true, wrap: true },
  ...metrics.map(metric => ({
    ...metric, width: 'w-24', align: 'right' as const,
    cell: (row: WorkBalance) => quantity(row[metric.key], row.unitName),
  })),
  { key: 'state', label: 'Состояние общего объёма', width: 'w-52', wrap: true, cell: row => <BalanceStatus row={row} /> },
];

function BalanceStatus({ row }: { row: WorkBalance }) {
  return <div className="grid gap-1">
    <div><WorkStatus state={row.state} /></div>
    {row.needsCrewReview && <div><StatusText tone="warning">Нужна сверка бригады</StatusText></div>}
  </div>;
}

export function AssignmentBalances({ balances }: { balances: WorkBalance[] }) {
  if (!balances.length) return null;
  return <section aria-labelledby="daily-assignment-balances" className="grid gap-2">
    <h2 id="daily-assignment-balances" className="text-title-medium">Объёмы по графику</h2>
    <div className="hidden lg:block">
      <DataGrid rows={balances} columns={balanceColumns} rowKey={row => row.scheduleWorkId} />
    </div>
    <div className={`${LIST_CONTAINER} divide-y divide-outline-variant rounded-md border border-outline-variant lg:hidden`}>
      {balances.map(row => <ListItem key={row.scheduleWorkId} passive headline={<span className="whitespace-normal">{row.name}</span>}
        supporting={<div className="grid gap-2">
          <BalanceStatus row={row} />
          <dl className="grid grid-cols-2 gap-2 sm:grid-cols-5">
            {metrics.map(metric => <div key={metric.key}>
              <dt className="text-label-medium text-on-surface-variant">{metric.label}</dt>
              <dd className="text-body-medium text-on-surface">{quantity(row[metric.key], row.unitName)}</dd>
            </div>)}
          </dl>
        </div>} />)}
    </div>
  </section>;
}

export function AssignmentRows({ rows, onEdit, onToggle, busy }: {
  rows: AssignmentRow[];
  onEdit?: (row: AssignmentRow) => void;
  onToggle?: (row: AssignmentRow) => void;
  busy?: boolean;
}) {
  if (!rows.length) return <p className="px-4 py-4 text-body-medium text-on-surface-variant">На эту дату работ нет</p>;
  return <div className={`${LIST_CONTAINER} divide-y divide-outline-variant`}>
    {rows.map(row => <ListItem key={row.id ?? row.scheduleWorkId} passive
      headline={<span className="whitespace-normal">{row.name}</span>}
      supporting={<div className="grid gap-1">
        <span>{row.sectionId ? row.sectionName ?? 'Раздел недоступен' : 'По стройке в целом'}</span>
        <span>На день: {row.plannedVolume == null
          ? `без объёма · ${row.unitName ?? 'единица недоступна'}` : quantity(row.plannedVolume, row.unitName)}</span>
        <RowStatus row={row} />
      </div>}
      action={onEdit && onToggle && <RowActionsMenu ariaLabel={`Действия: ${row.name}`} actions={[
        { key: 'edit', label: 'Уточнить объём', icon: Edit, disabled: busy, onSelect: () => onEdit(row) },
        { key: 'toggle', label: row.isExtra ? (row.excluded ? 'Восстановить задание' : 'Отменить задание')
            : row.excluded ? 'Вернуть в задание' : 'Убрать на этот день',
          icon: row.excluded ? Undo : Remove, disabled: busy, onSelect: () => onToggle(row) },
      ]} />} />)}
  </div>;
}
