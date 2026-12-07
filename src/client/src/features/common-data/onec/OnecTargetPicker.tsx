import { useState } from 'react';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { useOnecTargets } from '@/shared/api/onecNomenclature';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Modal } from '@/shared/ui/Modal';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { TextField } from '@/shared/ui/TextField';
import { onecError } from './onecErrors';

export function OnecTargetPicker({ currentId, initialQuery, busy, onClose, onSave }: {
  currentId?: string;
  initialQuery: string;
  busy: boolean;
  onClose: () => void;
  onSave: (id: string) => Promise<void>;
}) {
  const [query, setQuery] = useState(initialQuery);
  const [selected, setSelected] = useState<string>();
  const [error, setError] = useState('');
  const debounced = useDebouncedValue(query.trim(), 250);
  const result = useOnecTargets(debounced);
  const loading = result.isPending || query.trim() !== debounced;
  const items = result.data?.pages.flatMap(page => page.items).filter(item => item.id !== currentId) ?? [];
  const selectedIsVisible = items.some(item => item.id === selected);

  async function save() {
    if (!selected || !selectedIsVisible || busy) return;
    setError('');
    try { await onSave(selected); }
    catch (failure) { setError(onecError(failure, 'Не удалось сохранить связь')); }
  }

  return <Modal open onOpenChange={open => { if (!open) onClose(); }}
    title={currentId ? 'Изменить связь' : 'Назначить связь'} busy={busy} nothingToLose
    footer={<>
      <Button onClick={onClose} disabled={busy}>Отмена</Button>
      <Button variant="filled" loading={busy} disabled={loading || result.isError || !selectedIsVisible}
        onClick={() => void save()}>Сохранить связь</Button>
    </>}>
    <div className="space-y-3">
      <TextField label="Поиск карточки BHS.CRG" value={query} disabled={busy}
        onChange={event => { setQuery(event.target.value); setSelected(undefined); setError(''); }} />
      {error && <Banner tone="error">{error}</Banner>}
      {loading ? <p role="status">Ищем карточки…</p> : result.isError
        ? <Banner tone="error" actions={[{ label: 'Повторить поиск', onClick: () => void result.refetch() }]}>
          {onecError(result.error, 'Не удалось найти карточки')}
        </Banner>
        : <>
          {items.length > 0 && <RadioGroup label="Результаты поиска" value={selected} onChange={setSelected} disabled={busy}
            items={items.map(item => ({
              value: item.id, label: item.name ?? item.id,
              description: [item.type, item.article, item.unit, 'ID ' + item.id].filter(Boolean).join(' · '),
            }))} />}
          {!items.length && !result.hasNextPage && <p>Подходящие карточки не найдены.</p>}
          {result.hasNextPage && <Button loading={result.isFetchingNextPage} disabled={busy}
            onClick={() => void result.fetchNextPage()}>Ещё карточки</Button>}
        </>}
    </div>
  </Modal>;
}
