import { useRef, useState } from 'react';
import { useCoreCatalogTransition, type TransitionCatalog, type TransitionUnitGroup } from '@/shared/api/coreCatalogTransition';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { CircularProgress } from '@/shared/ui/CircularProgress';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { apiError } from '@/shared/utils/apiError';

const reasons = {
  unique: 'Одно совпадение',
  ambiguous: 'Несколько совпадений',
  missing: 'Совпадений нет',
  'ambiguous-field': 'Несколько полей единицы',
  unavailable: 'Подбор недоступен',
} satisfies Record<TransitionUnitGroup['state'], string>;

const groupKey = (group: TransitionUnitGroup) => JSON.stringify([group.value, group.state === 'ambiguous-field']);
const unitLabel = (group: TransitionUnitGroup) => `«${group.value}»`;

export function CatalogTransitionQueue({ catalog, label, canReadUnits }: {
  catalog: TransitionCatalog;
  label: string;
  canReadUnits: boolean;
}) {
  const query = useCoreCatalogTransition(catalog, canReadUnits);
  const [selectedKey, setSelectedKey] = useState<string | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const reading = query.isPending || query.isFetching;
  const preview = !reading && !query.isError ? query.data : undefined;
  const selected = preview?.groups.find(group => groupKey(group) === selectedKey);

  function openGroup(key: string | null) {
    setSelectedKey(key);
    requestAnimationFrame(() => heading.current?.focus());
  }

  return <section aria-label={label} className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="text-headline-small">{label}</h2>
      <Button variant="outlined" loading={reading} onClick={() => void query.refetch()}>
        {query.isError ? 'Повторить чтение' : 'Повторить проверку'}
      </Button>
    </div>
    {reading && <Card><div role="status" className="flex items-center gap-3">
      <CircularProgress size={24} />Сверяем типы и карточки, включая архив…
    </div></Card>}
    {!reading && query.isError && <Card title="Проверка прервана" invalid>
      <p role="alert">{apiError(query.error, 'Не удалось прочитать состав справочника')}</p>
    </Card>}
    {preview && <div className="grid items-start gap-4 md:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
      <Card flush title="Очередь сверки" className="min-w-0">
        <nav aria-label="Очередь сверки" className={LIST_CONTAINER}>
          <ListItem headline="Состав семейства" selected={!selected}
            supporting={preview.schemas.length ? `Типов в сверке: ${preview.schemas.length}` : undefined}
            onClick={() => openGroup(null)} />
          {preview.groups.map(group => <ListItem key={groupKey(group)} headline={unitLabel(group)}
            supporting={`${reasons[group.state]} · записей: ${group.cards.length}`} selected={group === selected}
            onClick={() => openGroup(groupKey(group))} />)}
        </nav>
      </Card>
      <Card className="min-w-0 wrap-anywhere">
        <h3 ref={heading} tabIndex={-1} className="text-title-large focus-ring rounded-sm">
          {selected ? `Единица ${unitLabel(selected)}` : 'Состав семейства'}
        </h3>
        {selected ? <GroupDetails group={selected} canSelectUnits={canReadUnits && preview.canSelectUnits}
          typeNames={new Map(preview.schemas.map(schema => [schema.id, schema.name]))} /> : <>
          {preview.reason && <p className="text-body-medium">{preview.reason}</p>}
          {preview.schemas.length > 0 && <ul aria-label="Типы в сверке" className="list-disc space-y-1 ps-5">
            {preview.schemas.map(schema => <li key={schema.id}>{schema.name}</li>)}
          </ul>}
          {preview.rootId && preview.groups.length === 0 && <p role="status">Текстовых единиц для сверки нет.</p>}
        </>}
      </Card>
    </div>}
  </section>;
}

function GroupDetails({ group, typeNames, canSelectUnits }: {
  group: TransitionUnitGroup;
  typeNames: ReadonlyMap<string, string>;
  canSelectUnits: boolean;
}) {
  return <>
    <p className="text-body-medium">{reasons[group.state]}</p>
    <h4 className="text-title-medium">Карточки · {group.cards.length}</h4>
    <ul className="list-disc space-y-2 ps-5">
      {group.cards.map(card => <li key={JSON.stringify([card.id, card.field])}>
        {card.name || card.id}{card.archived && ' · Архив'}
        <div className="text-body-small text-on-surface-variant">
          {typeNames.get(card.typeId)} · Поле «{card.field}»
        </div>
      </li>)}
    </ul>
    {canSelectUnits && group.candidates.length > 0 && <>
      <h4 className="text-title-medium">Совпадения в справочнике</h4>
      <ul className="list-disc space-y-1 ps-5">
        {group.candidates.map(candidate => <li key={candidate.id}>{candidate.name || candidate.id}</li>)}
      </ul>
    </>}
  </>;
}
