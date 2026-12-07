import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { TextField } from '@/shared/ui/TextField';
import { describe, targets, type Position } from './sample';

interface Props {
  position: Position;
  targetId?: string;
  catalog: boolean;
  canMatch: boolean;
  conflict: boolean;
  save: (targetId?: string) => boolean;
  reread: () => void;
}

export function PositionDetail({ position, targetId, catalog, canMatch, conflict, save, reread }: Props) {
  const [mode, setMode] = useState<'pick' | 'remove'>();
  const [query, setQuery] = useState('');
  const [picked, setPicked] = useState<string>();
  const [stale, setStale] = useState(false);
  const { target, localProblem, sourceProblem } = describe(position, targetId, catalog);
  const choices = targets.filter(item => !item.archived && item.id !== targetId &&
    [item.name, item.article, item.id].some(value => value.toLocaleLowerCase('ru').includes(query.trim().toLocaleLowerCase('ru'))));
  const openPicker = () => {
    setQuery(position.state ? '' : position.name);
    setPicked(undefined);
    setMode('pick');
  };
  const submit = (id?: string) => {
    setMode(undefined);
    setPicked(undefined);
    if (!save(id)) setStale(true);
  };

  return <section className="space-y-5" aria-label="Детали позиции">
    <div>
      <p className="text-label-medium text-on-surface-variant">{position.code} · {position.unit}</p>
      <h2 className="mt-1 text-title-large">{position.name}</h2>
      <p className="mt-1 break-words text-body-medium text-on-surface-variant">
        {position.path ? position.path + ' / ' + position.name
          : position.state === 'missing' ? 'Позиция отсутствует в текущем снимке' : 'Путь восстановлен частично'}
      </p>
    </div>

    {(sourceProblem || localProblem) && <Banner tone="warning">
      {sourceProblem && <div>1С · {sourceProblem}</div>}
      {localProblem && <div>BHS.CRG · {localProblem}</div>}
    </Banner>}

    <div className="space-y-2 border-y border-outline-variant py-4">
      <h3 className="text-title-small">Карточка BHS.CRG</h3>
      {target ? <div>
        <p className="text-body-large">{target.name}</p>
        <p className="text-body-medium text-on-surface-variant">{target.type} · ID {target.id}</p>
      </div> : <p className="text-body-medium text-on-surface-variant">
        {targetId ? 'Связь сохранена' : 'Связь не назначена'}
      </p>}
    </div>

    {stale ? <div className="space-y-2">
      <Banner tone="error">{conflict ? 'Связь изменилась в другом окне. Сохраните решение после повторного чтения.' : 'Перечитайте позицию.'}</Banner>
      <Button variant="outlined" onClick={() => { reread(); setStale(false); }}>Перечитать</Button>
    </div> : mode === 'pick' ? <div className="space-y-3">
      <TextField label="Поиск карточки BHS.CRG" value={query} onChange={event => {
        setQuery(event.target.value);
        setPicked(undefined);
      }} />
      {choices.length ? <div className="max-h-64 overflow-auto px-2">
        <RadioGroup label="Результаты поиска" value={picked} onChange={setPicked} items={choices.map(item => ({
          value: item.id, label: item.name, description: [item.article, item.type, item.unit, 'ID ' + item.id].join(' · '),
        }))} />
      </div> : <p className="text-body-medium text-on-surface-variant">Карточки по запросу не найдены.</p>}
      <div className="flex flex-wrap gap-2">
        <Button variant="filled" disabled={!picked} onClick={() => { if (picked) submit(picked); }}>Сохранить связь</Button>
        <Button onClick={() => setMode(undefined)}>Отмена</Button>
      </div>
    </div> : mode === 'remove' ? <div className="space-y-2">
      <p className="text-body-medium">Снять сохранённую связь для {position.code}?</p>
      <div className="flex flex-wrap gap-2">
        <Button variant="filled" onClick={() => submit()}>Подтвердить снятие</Button>
        <Button onClick={() => setMode(undefined)}>Отмена</Button>
      </div>
    </div> : canMatch && <div className="flex flex-wrap gap-2">
      {catalog && !position.state && <Button variant="filled" onClick={openPicker}>
        {targetId ? 'Изменить связь' : 'Назначить связь'}
      </Button>}
      {targetId && <Button variant="outlined" onClick={() => setMode('remove')}>Снять связь</Button>}
    </div>}
  </section>;
}
