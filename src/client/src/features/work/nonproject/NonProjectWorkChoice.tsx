import { useState } from 'react';
import { useNonProjectWorkTypes, type WorkChoice } from '@/shared/api/nonProjectWork';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { Banner } from '@/shared/ui/Banner';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';

export interface WorkInput {
  workTypeId?: string | null;
  unitId?: string | null;
  unitName?: string | null;
  workTypeName?: string | null;
  description?: string | null;
}

const modes = [
  { value: 'catalog', label: 'Справочник' },
  { value: 'description', label: 'Свободное описание' },
] as const;

export function NonProjectWorkChoice({ value, original, onChange, office = false }: {
  value: WorkInput; original?: WorkInput; onChange: (value: WorkInput) => void; office?: boolean;
}) {
  const custom = !value.workTypeId && value.description !== undefined;
  const [search, setSearch] = useState('');
  const query = useNonProjectWorkTypes(useDebouncedValue(search.trim(), 250), office, !custom);
  const catalogue = query.data?.items ?? [];
  // При возврате к исходному виду редактор отчёта предлагает единицу из строки или задания.
  const originalChoice = original?.workTypeId && original.unitId ? {
    id: original.workTypeId, name: original.workTypeName ?? 'Исходный вид работы',
    unitId: original.unitId, unitName: original.unitName ?? undefined,
  } : undefined;
  const options = originalChoice ? [originalChoice, ...catalogue.filter(item => item.id !== originalChoice.id)] : catalogue;
  const current = options.find(o => o.id === value.workTypeId);
  const selected = value.workTypeId ? [{
    id: value.workTypeId, name: current?.name ?? value.workTypeName ?? 'Выбранный вид работы',
    unitId: value.unitId ?? '', unitName: value.unitName ?? (current?.unitId === value.unitId ? current?.unitName : undefined),
  }, ...options.filter(item => item.id !== value.workTypeId || office && item.unitId !== value.unitId)] : options;
  // При перевыдаче старая и текущая единицы одного вида — разные варианты работы.
  const keyOf = (item: WorkChoice) => office ? `${item.id}/${item.unitId}` : item.id;
  const chosenKey = value.workTypeId ? keyOf(selected[0]) : undefined;

  function switchMode(next: boolean) {
    if (custom === next) return;
    onChange({ description: next ? '' : undefined, workTypeId: null, unitId: null, unitName: null, workTypeName: null });
  }

  return <div className="grid gap-2">
    <div><SegmentedButton items={[...modes]} aria-label="Как указать работу"
      value={custom ? 'description' : 'catalog'} onChange={mode => switchMode(mode === 'description')} /></div>
    {custom ? <TextField label="Описание работы" value={value.description ?? ''}
      onChange={event => onChange({ ...value, description: event.target.value })} /> : <>
      <SearchInput ariaLabel="Поиск вида работы" value={search} onChange={setSearch} />
      {query.isError && <Banner tone="error">Не удалось загрузить виды работ.</Banner>}
      <Select label="Вид работы" value={chosenKey} placeholder="Выберите вид работы"
        onValueChange={key => {
          const choice = selected.find(item => keyOf(item) === key);
          if (choice) onChange({ workTypeId: choice.id, unitId: choice.unitId, unitName: choice.unitName, workTypeName: choice.name });
        }}>
        {selected.map(item => <SelectItem key={keyOf(item)} value={keyOf(item)}>
          {item.name}{item.unitName ? ` · ${item.unitName}` : ''}
        </SelectItem>)}
      </Select>
    </>}
  </div>;
}
