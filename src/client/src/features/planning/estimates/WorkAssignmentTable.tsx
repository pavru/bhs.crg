import type { WorkAssignmentChoice } from '@/shared/api/planningMatches';
import { groupPath, UNGROUPED } from '@/shared/api/workTypeGroups';
import { formatInput, formatQuantity } from '@/shared/format/format';
import { useMedia } from '@/shared/hooks/useMedia';
import { Button, IconButton } from '@/shared/ui/Button';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Icon } from '@/shared/ui/Icon';
import { Add, Delete, Star } from '@/shared/ui/icons';
import { NumberInput } from '@/shared/ui/NumberInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { apiError } from '@/shared/utils/apiError';
import type { AssignmentTableState } from './useWorkAssignmentTable';

type Mode = WorkAssignmentChoice['mode'];
type Row = AssignmentTableState['rows'][number];

export function WorkAssignmentTable({ state, sourceVolume, sample }: {
  state: AssignmentTableState; sourceVolume: number | null; sample?: string;
}) {
  const table = useMedia('(min-width: 1024px)');
  function selectWork(row: Row) {
    return (
      <Select label="Вид работы" value={row.workTypeId}
        placeholder={state.types.data?.missing ? 'Классификатор не заведён' : 'Выберите вид работы'}
        disabled={!state.choices?.length} hint={state.types.data?.missing?.error}
        onValueChange={workTypeId => state.update(row.key, { workTypeId, unitId: null, factor: '', volume: '' })}>
        {row.workTypeId && !state.choices?.some(x => x.id === row.workTypeId) && <SelectItem value={row.workTypeId} disabled>
          {row.target?.name ?? 'Выбранный вид недоступен'}
        </SelectItem>}
        {state.choices?.map(choice => <SelectItem key={choice.id} value={choice.id}
          disabled={state.rows.some(x => x.key !== row.key && x.workTypeId === choice.id)}>
          {choice.code ? `${choice.code} ${choice.name}` : choice.name}
        </SelectItem>)}
      </Select>
    );
  }
  const role = (row: Row) => row.primary ? <StatusText tone="primary" icon={Star}>Основной вид</StatusText>
    : <Button onClick={() => state.makePrimary(row.key)}
      aria-label={`Сделать основным — ${row.target?.name ?? 'вид работы'}`}>Сделать основным</Button>;
  const mode = (row: Row) => <Select density="dense" aria-label="Способ задания объёма"
    value={row.mode} onValueChange={mode => state.update(row.key, { mode: mode as Mode })}>
    <SelectItem value="factor">По коэффициенту</SelectItem><SelectItem value="explicit">Явный ввод</SelectItem>
  </Select>;
  const amount = (row: Row) => row.mode === 'explicit' && state.batch
    ? <StatusText tone="warning">Нужен ввод по строкам</StatusText>
    : <NumberInput label={row.mode === 'explicit' ? 'Объём работы' : 'Коэффициент пересчёта'}
      unit={row.mode === 'explicit' ? row.unitName : null} disabled={!row.target}
      value={row.mode === 'explicit' ? row.volume : row.factor}
      placeholder={row.mode === 'factor' && row.suggested !== null ? formatInput(row.suggested) : undefined}
      onChange={value => state.update(row.key, row.mode === 'explicit' ? { volume: value } : { factor: value })} />;
  const preview = (row: Row) => {
    if (row.mode === 'explicit') return row.value === null ? null
      : <span className="tabular-nums">{formatQuantity(row.value)} {row.unitName}</span>;
    if (!row.unitName) return null;
    return <div className="space-y-0.5 text-body-small tabular-nums">
      <p className="text-on-surface-variant">{state.sourceUnit ?? 'без единицы'} → {row.unitName}</p>
      {sourceVolume !== null && row.value !== null && <p>
        {sample ? `например, ${sample}: ` : ''}{formatQuantity(sourceVolume)} × {formatQuantity(row.value)} ={' '}
        <b className="font-medium">{formatQuantity(sourceVolume * row.value)} {row.unitName}</b>
        {row.suggested !== null && !row.factor.trim() && ' · коэффициент предложен единицами'}
      </p>}
    </div>;
  };
  const remove = (row: Row) => <IconButton icon={Delete} onClick={() => state.remove(row.key)}
    label={`Снять назначение — ${row.target?.name ?? 'вид работы'}`} />;
  const columns: DataGridColumn<Row>[] = [
    { key: 'name', label: 'Вид работы', rowHeader: true, wrap: true, cell: selectWork },
    { key: 'role', label: 'Роль', width: 'w-36', cell: role },
    { key: 'mode', label: 'Способ задания', width: 'w-40', cell: mode },
    { key: 'amount', label: 'Значение', width: 'w-36', cell: amount },
    { key: 'volume', label: 'Плановый объём', width: 'w-32', wrap: true, cell: preview },
    { key: 'actions', label: 'Действие', cell: remove },
  ];

  return <section aria-label="Назначения работ" className="space-y-2">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="text-title-medium">Назначения</h3>
      <div className="flex flex-wrap items-center gap-2">
        {state.groups.data && <Select variant="chip" aria-label="Группа видов работ" value={state.branch}
          emptyItem="Все группы" onValueChange={state.setBranch}>
          <SelectItem value={UNGROUPED}>Без группы</SelectItem>
          {state.groups.data.map(group => <SelectItem key={group.id} value={group.id}>{groupPath(group)}</SelectItem>)}
        </Select>}
        <Button variant="outlined" icon={<Icon icon={Add} size={18} />} onClick={() => state.add()}>Добавить вид</Button>
      </div>
    </div>
    {(state.types.isError || state.filtered.isError) && <p role="alert" className="text-body-medium text-error">
      {apiError(state.filtered.error ?? state.types.error, 'Не удалось прочитать виды работ.')}
    </p>}
    {table ? <DataGrid rows={state.rows} columns={columns} rowKey={row => String(row.key)} density="compact" />
      : <div className="space-y-2">
      {state.rows.map(row => <div key={row.key} className="space-y-2 rounded-md border border-outline-variant p-3">
        <div className="flex items-start gap-1"><div className="min-w-0 flex-1">{selectWork(row)}</div>{remove(row)}</div>
        {role(row)}
        <div className="grid items-start gap-2 sm:grid-cols-2">{mode(row)}{amount(row)}</div>
        {preview(row)}
      </div>)}
    </div>}
  </section>;
}
