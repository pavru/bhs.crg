import { useState } from 'react';
import { useNonProjectWorkTypes, type WorkChoice } from '@/shared/api/nonProjectWork';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';

export interface WorkInput {
  workTypeId?: string | null;
  unitId?: string | null;
  description?: string | null;
}

export function NonProjectWorkChoice({ value, label, onChange, office = false }: {
  value: WorkInput; label?: string; onChange: (value: WorkInput, choice?: WorkChoice) => void; office?: boolean;
}) {
  const [custom, setCustom] = useState(!value.workTypeId && value.description !== undefined);
  const [search, setSearch] = useState('');
  const query = useNonProjectWorkTypes(useDebouncedValue(search.trim(), 250), office, !custom);
  const options = query.data?.items ?? [];
  const selected = value.workTypeId && !options.some(o => o.id === value.workTypeId)
    ? [{ id: value.workTypeId, name: label ?? 'Выбранный вид работы', unitId: value.unitId ?? '' }, ...options] : options;

  function switchMode(next: boolean) {
    if (custom === next) return;
    setCustom(next);
    onChange(next ? { description: '', workTypeId: null, unitId: null } : { description: undefined, workTypeId: null, unitId: null });
  }

  return <div className="grid gap-2">
    <div role="group" aria-label="Как указать работу" className="flex flex-wrap gap-2">
      <Button variant={custom ? 'text' : 'tonal'} aria-pressed={!custom} onClick={() => switchMode(false)}>Справочник</Button>
      <Button variant={custom ? 'tonal' : 'text'} aria-pressed={custom} onClick={() => switchMode(true)}>Свободное описание</Button>
    </div>
    {custom ? <TextField label="Описание работы" value={value.description ?? ''}
      onChange={event => onChange({ ...value, description: event.target.value })} /> : <>
      <SearchInput ariaLabel="Поиск вида работы" value={search} onChange={setSearch} />
      {query.isError && <Banner tone="error">Не удалось загрузить виды работ.</Banner>}
      <Select label="Вид работы" value={value.workTypeId ?? undefined} placeholder="Выберите вид работы"
        onValueChange={id => {
          const choice = selected.find(item => item.id === id);
          if (choice) onChange({ workTypeId: id, unitId: choice.unitId }, choice);
        }}>
        {selected.map(item => <SelectItem key={item.id} value={item.id}>
          {item.name}{item.unitName ? ` · ${item.unitName}` : ''}
        </SelectItem>)}
      </Select>
    </>}
  </div>;
}
