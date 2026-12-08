import { useId, useLayoutEffect, useRef } from 'react';
import { type RowMatchPreview } from '@/shared/api/planningMatches';
import { groupPath, UNGROUPED } from '@/shared/api/workTypeGroups';
import { formatExactDecimal } from '@/shared/format/format';
import { useMedia } from '@/shared/hooks/useMedia';
import { Button, IconButton } from '@/shared/ui/Button';
import { Icon } from '@/shared/ui/Icon';
import { Add, ArrowDropDown, Delete, Star } from '@/shared/ui/icons';
import { Menu, MenuRadioGroup, MenuRadioItem } from '@/shared/ui/Menu';
import { ModalExit } from '@/shared/ui/Modal';
import { NumberInput } from '@/shared/ui/NumberInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { WindowStep } from '@/shared/ui/WindowStep';
import { apiError } from '@/shared/utils/apiError';
import { type AssignmentTableState } from './useWorkAssignmentTable';

type Assignment = AssignmentTableState['rows'][number];
type Issue = { workTypeId: string; text: string; catalogChanged: boolean };

export function RowAssignmentEditor({
  state, active, focus, busy, onSelect, onAdd, onRemove, onChange, onCreate, openEditor, onBack, clearFocus, result, issue, onRefreshCatalog,
}: {
  state: AssignmentTableState;
  active: number | undefined;
  focus: number | undefined;
  busy: boolean;
  onSelect: (key: number, moveFocus: boolean) => void;
  onAdd: () => void;
  onRemove: (key: number) => void;
  onChange: () => void;
  onCreate?: () => void;
  openEditor: boolean;
  onBack: () => void;
  clearFocus: () => void;
  onRefreshCatalog: () => void;
  result: RowMatchPreview | null;
  issue: Issue | null;
}) {
  const compact = useMedia('(max-width: 899.98px)');
  const selected = state.rows.find(row => row.key === active);
  const items = result?.assignments;
  const change = (key: number, patch: Parameters<AssignmentTableState['update']>[1]) => {
    state.update(key, patch);
    onChange();
  };
  const editor = selected && <EditAssignment row={selected} state={state} focused={selected.key === focus}
    clearFocus={clearFocus} busy={busy} onChange={patch => change(selected.key, patch)}
    onPrimary={() => { state.makePrimary(selected.key); onChange(); }}
    onRemove={() => onRemove(selected.key)}
    item={items?.find(x => x.workTypeId === selected.workTypeId)}
    issue={issue?.workTypeId === selected.workTypeId ? issue : null}
    onRefreshCatalog={compact ? onRefreshCatalog : undefined} />;

  function back() {
    onBack();
    requestAnimationFrame(() => document.getElementById(`row-assignment-${active}`)?.focus());
  }

  return <section aria-label="Назначения работ" className="space-y-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="text-title-medium">Назначения</h2>
      <div className="flex flex-wrap gap-2">
        {state.groups.data && <Select variant="chip" emptyItem="Все группы" aria-label="Группа видов работ"
          value={state.branch} onValueChange={state.setBranch} disabled={busy}>
          <SelectItem value={UNGROUPED}>Без группы</SelectItem>
          {state.groups.data.map(group => <SelectItem key={group.id} value={group.id}>{groupPath(group)}</SelectItem>)}
        </Select>}
        <Button id="row-assignment-add" variant="outlined" multiline icon={<Icon icon={Add} size={18} />}
          onClick={onAdd} disabled={busy}>Добавить назначение</Button>
      </div>
    </div>
    {(state.types.isError || state.filtered.isError) && <p role="alert" className="text-body-medium text-error">
      {apiError(state.filtered.error ?? state.types.error, 'Не удалось прочитать виды работ.')}
    </p>}
    {state.types.isLoading && <p role="status" className="text-body-medium">Читаем виды работ…</p>}
    {state.types.data?.missing && <p className="text-body-medium text-on-surface-variant">{state.types.data.missing.error}</p>}
    <div className="grid min-w-0 items-start gap-4 min-[900px]:grid-cols-2">
      <ul className="min-w-0 space-y-1" aria-label="Состав назначений">
        {state.rows.map(row => {
          const preview = items?.find(x => x.workTypeId === row.workTypeId);
          const failure = issue?.workTypeId === row.workTypeId ? issue.text : row.exactMissing;
          return <li key={row.key}>
            <Button id={`row-assignment-${row.key}`} multiline fullWidth className="justify-start! text-left"
              variant={active === row.key ? 'tonal' : 'text'} aria-pressed={active === row.key} disabled={busy}
              onClick={() => onSelect(row.key, false)}>
              <span className="min-w-0 break-words">
                {preview?.workTypeName ?? row.target?.name ?? (row.workTypeId ? 'Выбранный вид недоступен' : 'Выберите вид')}
                <span className="block text-body-small">
                  {row.primary && 'Основной вид · '}
                  {failure ?? (preview?.volume != null ? `${formatExactDecimal(preview.volume)} ${preview.unit}`
                    : preview?.reason ?? 'Объём ожидает проверки')}
                </span>
              </span>
            </Button>
          </li>;
        })}
      </ul>
      {!compact && editor}
    </div>
    {onCreate && <Button multiline onClick={onCreate} disabled={busy}>Создать вид в классификаторе</Button>}
    {compact && openEditor && editor && <WindowStep title="Назначение" isDirty={false}
      onBack={back} footer={<ModalExit>К списку</ModalExit>}>{editor}</WindowStep>}
  </section>;
}

function EditAssignment({ row, state, focused, clearFocus, busy, onChange, onPrimary, onRemove, item, issue, onRefreshCatalog }: {
  row: Assignment;
  state: AssignmentTableState;
  focused: boolean;
  clearFocus: () => void;
  busy: boolean;
  onChange: (patch: Parameters<AssignmentTableState['update']>[1]) => void;
  onPrimary: () => void;
  onRemove: () => void;
  item: RowMatchPreview['assignments'][number] | undefined;
  issue: Issue | null;
  onRefreshCatalog?: () => void;
}) {
  const selector = useRef<HTMLDivElement>(null);
  const issueId = useId();
  useLayoutEffect(() => {
    if (!focused) return;
    let attempts = 0;
    let frame = requestAnimationFrame(moveFocus);
    function moveFocus() {
      const field = selector.current?.querySelector<HTMLButtonElement>('[role="combobox"]');
      if (!field || field.closest('[hidden]')) {
        if (++attempts < 5) frame = requestAnimationFrame(moveFocus);
        return;
      }
      field.focus();
      clearFocus();
    }
    return () => cancelAnimationFrame(frame);
  }, [focused, clearFocus]);

  const byFactor = row.mode === 'factor';
  const label = byFactor ? 'Коэффициент' : 'Количество';
  const name = item?.workTypeName ?? row.target?.name ?? 'Новое назначение';
  const factor = item?.factor ?? row.suggestedExact;
  const canUseDefaultUnit = issue?.catalogChanged && byFactor && row.target?.unitId && row.unitId !== row.target.unitId;
  const suggestion = byFactor && !row.factor.trim() && factor ? formatExactDecimal(factor) : null;
  return <section aria-label={name} className="min-w-0 space-y-3 rounded-lg border border-outline-variant p-3">
    <div className="flex items-start gap-2">
      <h3 className="min-w-0 flex-1 break-words text-title-medium">{name}</h3>
      <IconButton icon={Delete} label={`Убрать назначение — ${name}`} onClick={onRemove} disabled={busy} />
    </div>
    <div ref={selector} className="min-w-0">
      <Select label={row.target ? 'Заменить вид работы' : 'Вид работы'} value=""
        placeholder="Выберите вид" disabled={busy || !state.choices?.length}
        onValueChange={workTypeId => onChange({ workTypeId, unitId: null, factor: '', volume: '' })}>
        {state.choices?.map(choice => <SelectItem key={choice.id} value={choice.id}
          disabled={state.rows.some(x => x.workTypeId === choice.id)}>{choice.name}</SelectItem>)}
      </Select>
      {!state.types.isLoading && !state.types.data?.missing && state.choices?.length === 0 &&
        <p className="text-body-small text-on-surface-variant">В выбранной группе нет доступных видов.</p>}
    </div>
    {row.primary ? <StatusText icon={Star} tone="primary">Основной вид</StatusText>
      : <Button onClick={onPrimary} multiline disabled={busy} aria-label={`Сделать основным — ${name}`}>Сделать основным</Button>}
    <div className="space-y-1" role="group" aria-label="Расчёт объёма"
      aria-describedby={issue || row.exactMissing ? issueId : undefined}>
      <Menu disabled={busy} trigger={<Button className="-ml-3" aria-label={`Способ расчёта: ${label}`}
        trailingIcon={<Icon icon={ArrowDropDown} size={20} />}>{label}</Button>}>
        <MenuRadioGroup value={row.mode} onValueChange={mode => onChange({ mode: mode as Assignment['mode'] })}>
          <MenuRadioItem value="factor">По коэффициенту</MenuRadioItem>
          <MenuRadioItem value="explicit">Ввести количество</MenuRadioItem>
        </MenuRadioGroup>
      </Menu>
      <NumberInput label={label} value={byFactor ? row.factor : row.volume} disabled={!row.target || busy}
        describeUnit unit={byFactor ? null : item?.unit ?? row.unitName}
        placeholder={suggestion ?? undefined} onChange={value => onChange(byFactor ? { factor: value } : { volume: value })} />
      {byFactor && row.target && <p className="text-body-small text-on-surface-variant">
        {state.sourceUnit ?? 'Без единицы'} → {item?.unit ?? row.unitName ?? '—'}
        {suggestion && ` · предложенный коэффициент ${suggestion}`}
      </p>}
            {(issue ?? row.exactMissing) && <p id={issueId} className="text-body-small text-error">{issue?.text ?? row.exactMissing}</p>}
      {issue?.catalogChanged && onRefreshCatalog && <Button multiline disabled={busy} onClick={onRefreshCatalog}>
        Перечитать справочник
      </Button>}
      {canUseDefaultUnit && <Button multiline disabled={busy} onClick={() => onChange({ unitId: null })}>
        Использовать единицу вида{row.target?.unitName ? ` «${row.target.unitName}»` : ''}
      </Button>}
      {item && <p className="text-body-medium tabular-nums">{item.volume === null
        ? item.reason : `Объём в плане · ${formatExactDecimal(item.volume)} ${item.unit}`}</p>}
    </div>
  </section>;
}
