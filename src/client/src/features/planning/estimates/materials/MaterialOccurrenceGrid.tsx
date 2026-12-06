import { costHidden } from '@/shared/api/planningEstimates';
import { MATERIAL_OCCURRENCES_PAGE, type MaterialOccurrence, type MaterialOccurrences, type MaterialTarget } from '@/shared/api/planningMatches';
import { formatAmount, formatCount, formatQuantity } from '@/shared/format/format';
import { Button } from '@/shared/ui/Button';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { StatusText } from '@/shared/ui/StatusText';
import { materialTargetLabel, sourceLabel } from './materialWorkspaceLabels';

export function OccurrencePages({ page, offset, onChange, busy }: {
  page: MaterialOccurrences; offset: number; onChange: (offset: number) => void; busy: boolean;
}) {
  const previous = offset > 0;
  const next = page.nextOffset;
  if (page.total === 0) return null;
  return <div className="flex flex-wrap items-center justify-between gap-2">
    <p className="text-body-small text-on-surface-variant">
      {formatCount(offset + 1)}–{formatCount(offset + page.items.length)} из {formatCount(page.total)} вх.
    </p>
    {(previous || next !== null) && <div className="flex gap-2">
      <Button variant="text" disabled={!previous || busy} onClick={() => onChange(Math.max(0, offset - MATERIAL_OCCURRENCES_PAGE))}>Назад</Button>
      <Button variant="text" disabled={next === null || busy} onClick={() => { if (next !== null) onChange(next); }}>Дальше</Button>
    </div>}
  </div>;
}

export function MaterialOccurrenceGrid({ page, onRow, onEdit }: {
  page: MaterialOccurrences; onRow?: (item: MaterialOccurrence) => void; onEdit?: (item: MaterialOccurrence) => void;
}) {
  const columns: DataGridColumn<MaterialOccurrence>[] = [
    { key: 'row', label: 'Строка ЛСР', rowHeader: true, wrap: true, cell: item => <div>
      {onRow ? <Button variant="text" aria-label={`Перейти к строке ЛСР № ${item.rowNumber ?? item.rowOrder}`}
        onClick={() => onRow(item)}>№ {item.rowNumber ?? item.rowOrder}</Button>
        : <span>№ {item.rowNumber ?? item.rowOrder}</span>}
      <div className="text-body-small text-on-surface-variant">{item.section?.name ?? item.section?.code ?? 'Вне разделов'}</div>
      <div className="text-body-small text-on-surface-variant">{item.rowName}</div>
    </div> },
    { key: 'source', label: 'Источник', wrap: true, cell: item => <div>
      {sourceLabel[item.source]}<div className="text-body-small text-on-surface-variant">{item.justification}</div>
    </div> },
    { key: 'quantity', label: 'Количество', align: 'right', cell: item => `${formatQuantity(item.quantity)} ${item.unit ?? ''}`.trimEnd() },
    { key: 'target', label: 'Карточка номенклатуры', wrap: true, cell: item => <OccurrenceTarget target={item.target} /> },
  ];
  if (!costHidden(page.hidden)) columns.push(
    { key: 'price', label: 'Цена', align: 'right', cell: item => item.cost?.unitPrice == null ? null : formatAmount(item.cost.unitPrice) },
    { key: 'amount', label: 'Сумма', align: 'right', cell: item => item.cost?.amount == null ? null : formatAmount(item.cost.amount) },
  );
  if (onEdit) columns.push({ key: 'edit', label: 'Действие', cell: item => (!page.frozen || item.target === null) && (
    <Button variant="text" aria-label={`Изменить вхождение в строке № ${item.rowNumber ?? item.rowOrder}`}
      onClick={() => onEdit(item)}>{item.target ? 'Изменить' : 'Привязать'}</Button>
  ) });
  return <DataGrid rows={page.items} columns={columns} rowKey={item => item.id} density="compact" />;
}

function OccurrenceTarget({ target }: { target: MaterialTarget | null }) {
  if (target?.archived || target?.missing) return <StatusText tone="warning">{materialTargetLabel(target)}</StatusText>;
  return <>{materialTargetLabel(target)}</>;
}
