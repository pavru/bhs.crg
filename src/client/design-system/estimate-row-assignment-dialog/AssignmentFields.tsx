import { useId, useLayoutEffect, useRef } from 'react';
import { Button, IconButton } from '@/shared/ui/Button';
import { Icon } from '@/shared/ui/Icon';
import { ArrowDropDown, Delete, Star } from '@/shared/ui/icons';
import { Menu, MenuRadioGroup, MenuRadioItem } from '@/shared/ui/Menu';
import { NumberInput } from '@/shared/ui/NumberInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { caption, preview, source, suggestedFactor, type Assignment, type WorkType } from './fixtures';

export type EditorProps = {
  row: Assignment;
  target: WorkType | undefined;
  candidates: readonly WorkType[];
  used: readonly string[];
  focus: boolean;
  onFocus: () => void;
  onChange: (patch: Partial<Assignment>) => void;
  onPrimary: () => void;
  onRemove: () => void;
};

export function IdentityFields({ row, target, candidates, used, focus, onFocus, onChange, onPrimary, onRemove }: EditorProps) {
  const selector = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    if (!focus) return;
    let tries = 0;
    let frame = requestAnimationFrame(focusWhenVisible);
    function focusWhenVisible() {
      const field = selector.current?.querySelector<HTMLButtonElement>('[role="combobox"]');
      if (!field || field.closest('[hidden]')) {
        // После закрытия шага классификатора форма сначала возвращает фокус инициатору.
        if (++tries < 5) frame = requestAnimationFrame(focusWhenVisible);
        return;
      }
      field.focus();
      onFocus();
    }
    return () => cancelAnimationFrame(frame);
  }, [focus, onFocus]);
  const options = target && !candidates.some(item => item.id === target.id) ? [target, ...candidates] : candidates;
  const name = target ? caption(target) : 'Новое назначение';
  return <div className="space-y-2">
    <div className="flex items-start gap-2">
      <h3 className="min-w-0 flex-1 break-words text-title-medium">{name}</h3>
      <IconButton icon={Delete} label={`Убрать назначение — ${name}`} onClick={onRemove} />
    </div>
    <div ref={selector} id={`assignment-control-${row.key}`} className="min-w-0">
      <Select label={target ? "Заменить вид работы" : "Вид работы"} value="" placeholder="Выберите вид"
        onValueChange={type => onChange({ type, factor: '', volume: '' })}>
        {options.map(item => <SelectItem key={item.id} value={item.id}
          disabled={used.includes(item.id)}>{caption(item)}</SelectItem>)}
      </Select>
    </div>
    {row.primary ? <StatusText icon={Star} tone="primary">Основной вид</StatusText>
      : <Button onClick={onPrimary} aria-label={`Сделать основным — ${name}`}>Сделать основным</Button>}
  </div>;
}

export function QuantityFields({ row, target, onChange, modeInHeading = false }:
  Pick<EditorProps, 'row' | 'target' | 'onChange'> & { modeInHeading?: boolean }) {
  const result = preview(row, target);
  const issue = useId();
  const byFactor = row.mode === 'factor';
  const label = byFactor ? 'Коэффициент' : modeInHeading ? 'Количество' : 'Объём работы';
  const changeMode = (mode: string) => onChange({ mode: mode as Assignment['mode'] });
  const control = <NumberInput label={label} value={byFactor ? row.factor : row.volume} disabled={!target}
    unit={byFactor ? null : target?.unit}
    placeholder={byFactor && target ? suggestedFactor(target) || undefined : undefined}
    onChange={value => onChange(byFactor ? { factor: value } : { volume: value })} />;

  return <div className="space-y-2" role="group" aria-label="Расчёт объёма"
    aria-describedby={result.error ? issue : undefined}>
    {modeInHeading ? <div>
      <Menu trigger={<Button className="-ml-3" aria-label={`Способ расчёта: ${label}`}
        trailingIcon={<Icon icon={ArrowDropDown} size={20} />}>{label}</Button>}>
        <MenuRadioGroup value={row.mode} onValueChange={changeMode}>
          <MenuRadioItem value="factor">По коэффициенту</MenuRadioItem>
          <MenuRadioItem value="explicit">Ввести количество</MenuRadioItem>
        </MenuRadioGroup>
      </Menu>
      {control}
    </div> : <div className="grid gap-3 sm:grid-cols-2">
      <Select label="Расчёт объёма" value={row.mode} onValueChange={changeMode}>
        <SelectItem value="factor">По коэффициенту</SelectItem>
        <SelectItem value="explicit">Явный объём</SelectItem>
      </Select>
      {control}
    </div>}
    {target && row.mode === 'factor' && <p className="text-body-small text-on-surface-variant">
      {source.unit} → {target.unit}{!row.factor && suggestedFactor(target) && ' · коэффициент предложен по единицам'}
    </p>}
    {result.error ? <p id={issue} className="text-body-small text-error">{result.error}</p>
      : <p className="text-body-medium tabular-nums">Объём в плане · <b>{result.value} {target?.unit}</b></p>}
  </div>;
}

export function AssignmentCard({ editor, identityOnly = false, modeInHeading = false }: {
  editor: EditorProps; identityOnly?: boolean; modeInHeading?: boolean;
}) {
  return <section className="min-w-0 space-y-3 rounded-lg border border-outline-variant p-3">
    <IdentityFields {...editor} />
    {!identityOnly && <QuantityFields {...editor} modeInHeading={modeInHeading} />}
  </section>;
}
