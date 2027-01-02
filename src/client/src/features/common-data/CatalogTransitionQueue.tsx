import { useRef, useState } from 'react';
import { isAxiosError } from 'axios';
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
const cardCount = (group: TransitionUnitGroup) => new Set(group.cards.map(card => card.id)).size;
const cardNameKey = (name: string) => name.replaceAll(/[ \t\r\n\f\u00a0]+/g, ' ').trim();

function readError(error: unknown) {
  if (isAxiosError(error) && error.response?.status === 403) {
    return apiError({ response: error.response }, 'Недостаточно прав для сверки этого справочника.');
  }
  return apiError(error, 'Не удалось прочитать состав справочника');
}

export function CatalogTransitionQueue({ catalog, label, canReadUnits }: Readonly<{
  catalog: TransitionCatalog;
  label: string;
  canReadUnits: boolean;
}>) {
  const query = useCoreCatalogTransition(catalog, canReadUnits);
  const [selectedKey, setSelectedKey] = useState<string | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const paused = query.isPaused;
  const reading = query.isFetching;
  const idle = query.fetchStatus === 'idle';
  const preview = idle && query.isSuccess ? query.data : undefined;
  const selected = preview?.groups.find(group => groupKey(group) === selectedKey);

  function openGroup(key: string | null) {
    setSelectedKey(key);
    requestAnimationFrame(() => heading.current?.focus());
  }

  return <section aria-label={label} className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="text-headline-small">{label}</h2>
      <Button variant="outlined" disabled={paused} loading={reading} onClick={() => void query.refetch()}>
        {query.isError ? 'Повторить чтение' : 'Повторить проверку'}
      </Button>
    </div>
    {paused && <Card>
      <output className="block">Нет подключения. Сверка возобновится после восстановления связи.</output>
    </Card>}
    {reading && <Card><output className="flex items-center gap-3">
      <CircularProgress size={24} />Сверяем типы и карточки, включая архив…
    </output></Card>}
    {idle && query.isError && <Card title="Проверка прервана" invalid>
      <p role="alert">{readError(query.error)}</p>
    </Card>}
    {preview && <div className="grid items-start gap-4 md:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
      <Card flush title="Очередь сверки" className="min-w-0">
        <nav aria-label="Очередь сверки" className={LIST_CONTAINER}>
          <ListItem headline="Состав семейства" selected={!selected}
            supporting={preview.schemas.length ? `Типов в сверке: ${preview.schemas.length}` : undefined}
            onClick={() => openGroup(null)} />
          {preview.groups.map(group => <ListItem key={groupKey(group)} headline={unitLabel(group)}
            supporting={`${reasons[group.state]} · записей: ${cardCount(group)}`} selected={group === selected}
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
          {preview.rootId && preview.groups.length === 0 && <output className="block">Текстовых единиц для сверки нет.</output>}
        </>}
      </Card>
    </div>}
  </section>;
}

function groupCards(cards: TransitionUnitGroup['cards']) {
  const byId = new Map<string, { card: TransitionUnitGroup['cards'][number]; fields: Set<string> }>();
  const nameCounts = new Map<string, number>();
  for (const card of cards) {
    const existing = byId.get(card.id);
    if (existing) {
      existing.fields.add(card.field);
      continue;
    }
    byId.set(card.id, { card, fields: new Set([card.field]) });
    if (card.name) {
      const nameKey = cardNameKey(card.name);
      nameCounts.set(nameKey, (nameCounts.get(nameKey) ?? 0) + 1);
    }
  }
  return { cards: [...byId.values()], nameCounts };
}

function GroupDetails({ group, typeNames, canSelectUnits }: Readonly<{
  group: TransitionUnitGroup;
  typeNames: ReadonlyMap<string, string>;
  canSelectUnits: boolean;
}>) {
  const { cards, nameCounts } = groupCards(group.cards);
  return <>
    <p className="text-body-medium">{reasons[group.state]}</p>
    <h4 className="text-title-medium">Карточки · {cards.length}</h4>
    <ul className="list-disc space-y-2 ps-5">
      {cards.map(({ card, fields }) => <li key={card.id}>
        {card.name || card.id}{card.archived && ' · Архив'}
        <div className="text-body-small text-on-surface-variant">
          {typeNames.get(card.typeId)} · {fields.size > 1 ? 'Поля' : 'Поле'} {[...fields].map(field => `«${field}»`).join(', ')}
        </div>
        {card.name && (nameCounts.get(cardNameKey(card.name)) ?? 0) > 1 && (
          <div className="text-body-small text-on-surface-variant">ID {card.id}</div>
        )}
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
