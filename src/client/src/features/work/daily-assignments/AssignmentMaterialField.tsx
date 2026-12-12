import { useState } from 'react';
import { useAssignmentMaterials, type Choice } from '@/shared/api/dailyAssignments';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { Banner } from '@/shared/ui/Banner';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { apiError } from '@/shared/utils/apiError';

export function AssignmentMaterialField({ site, date, assignment, disabled, value, excluded, onPick }: {
  site: string;
  date: string;
  assignment: string;
  disabled: boolean;
  value?: string;
  excluded?: readonly string[];
  onPick: (material: Choice) => void;
}) {
  const [search, setSearch] = useState('');
  const query = useAssignmentMaterials(site, date, assignment, useDebouncedValue(search.trim(), 250), !disabled);
  const items = (query.data?.items ?? []).filter(item => !excluded?.includes(item.id));
  return <div className="space-y-2">
    {!disabled && <SearchInput ariaLabel="Поиск материала" value={search} onChange={setSearch} />}
    <Select label="Добавить материал" value={value ?? ''} disabled={disabled || items.length === 0} onValueChange={id => {
      const material = items.find(item => item.id === id);
      if (material) onPick(material);
    }}>
      {items.map(item => <SelectItem key={item.id} value={item.id}>{item.name}</SelectItem>)}
    </Select>
    {!disabled && query.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void query.refetch() }]}>
      {apiError(query.error, 'Не удалось загрузить материалы.')}
    </Banner>}
  </div>;
}
