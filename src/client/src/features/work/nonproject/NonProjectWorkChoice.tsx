import { useState } from 'react';
import { useNonProjectWorkTypes } from '@/shared/api/nonProjectWork';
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

export function NonProjectWorkChoice({ value, onChange, office = false }: {
  value: WorkInput; onChange: (value: WorkInput) => void; office?: boolean;
}) {
  const custom = !value.workTypeId && value.description !== undefined;
  const [search, setSearch] = useState('');
  const query = useNonProjectWorkTypes(useDebouncedValue(search.trim(), 250), office, !custom);
  const options = query.data?.items ?? [];
  const current = options.find(o => o.id === value.workTypeId);
  const selected = value.workTypeId ? [{
    id: value.workTypeId, name: current?.name ?? value.workTypeName ?? 'Выбранный вид работы',
    unitId: value.unitId ?? '', unitName: value.unitName ?? (current?.unitId === value.unitId ? current?.unitName : undefined),
  }, ...options.filter(item => item.id !== value.workTypeId)] : options;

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
      <Select label="Вид работы" value={value.workTypeId ?? undefined} placeholder="Выберите вид работы"
        onValueChange={id => {
          const choice = selected.find(item => item.id === id);
          if (choice) onChange({ workTypeId: id, unitId: choice.unitId, unitName: choice.unitName, workTypeName: choice.name });
        }}>
        {selected.map(item => <SelectItem key={item.id} value={item.id}>
          {item.name}{item.unitName ? ` · ${item.unitName}` : ''}
        </SelectItem>)}
      </Select>
    </>}
  </div>;
}
