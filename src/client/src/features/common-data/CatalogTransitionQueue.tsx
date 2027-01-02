import { useRef, useState, type ReactNode } from 'react';
import { isAxiosError } from 'axios';
import { useMutation } from '@tanstack/react-query';
import { saveTransitionDecisions, useCoreCatalogTransition, type CatalogTransition, type TransitionCatalog, type TransitionDecision,
  type TransitionDecisionCommand, type TransitionDecisionInput, type TransitionUnitGroup } from '@/shared/api/coreCatalogTransition';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { CircularProgress } from '@/shared/ui/CircularProgress';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { apiError } from '@/shared/utils/apiError';
import { newUuid } from '@/shared/utils/localId';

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

function prepareDraft(preview: CatalogTransition | undefined, canReadUnits: boolean) {
  const available = canReadUnits && !!preview?.canSelectUnits && preview.decisions !== undefined;
  const decisions = new Map<string, TransitionDecision[]>();
  for (const decision of (available ? preview?.decisions : undefined) ?? []) {
    const group = decisions.get(decision.value);
    if (group) group.push(decision);
    else decisions.set(decision.value, [decision]);
  }
  const forGroup = (group: TransitionUnitGroup) => group.state === 'ambiguous-field' ? [] : decisions.get(group.value) ?? [];
  const confirmed = (group: TransitionUnitGroup) => forGroup(group).length === group.cards.length;
  const batch = available ? (preview?.groups ?? []).filter(group => group.state === 'unique' && !confirmed(group)) : [];
  const batchCount = batch.reduce((count, group) => count + group.cards.length - forGroup(group).length, 0);
  return { available, forGroup, confirmed, batch, batchCount };
}

function uncertainDelivery(error: unknown) {
  return !isAxiosError(error) || !error.response || error.response.status >= 500;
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
  const draft = prepareDraft(preview, canReadUnits);
  const save = useMutation({
    mutationFn: ({ version, command }: { version: string; command: TransitionDecisionCommand }) =>
      saveTransitionDecisions(catalog, version, command),
    onSuccess: async () => { await query.refetch(); },
    onError: async error => {
      if (isAxiosError(error) && error.response?.status === 403) await query.refetch();
    },
  });
  function submit(inputs: TransitionDecisionInput[]) {
    if (!preview || !draft.available || save.isPending) return;
    save.mutate({ version: preview.version, command: { operationId: newUuid(), decisions: inputs } });
  }

  function openGroup(key: string | null) {
    setSelectedKey(key);
    requestAnimationFrame(() => heading.current?.focus());
  }

  return <section aria-label={label} className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="text-headline-small">{label}</h2>
      <Button variant="outlined" disabled={paused || save.isPending} loading={reading} onClick={() => {
        save.reset();
        void query.refetch();
      }}>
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
    {save.isError && <Card title="Не удалось подтвердить сохранение" invalid>
      <p role="alert">{apiError(save.error, 'Не удалось сохранить решения.')}</p>
      {draft.available && uncertainDelivery(save.error) && save.variables && <Button variant="outlined"
        onClick={() => { if (save.variables) save.mutate(save.variables); }}>Повторить сохранение</Button>}
    </Card>}
    {draft.available && save.isSuccess && <output className="block">Решения сохранены в черновике.</output>}
    {preview && <div className="grid items-start gap-4 md:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
      <Card flush title="Очередь сверки" className="min-w-0">
        <nav aria-label="Очередь сверки" className={LIST_CONTAINER}>
          <ListItem headline="Состав семейства" selected={!selected}
            supporting={preview.schemas.length ? `Типов в сверке: ${preview.schemas.length}` : undefined}
            onClick={() => openGroup(null)} />
          {preview.groups.map(group => <ListItem key={groupKey(group)} headline={unitLabel(group)}
            supporting={`${draft.confirmed(group) ? 'Решение сохранено' : reasons[group.state]} · записей: ${cardCount(group)}`} selected={group === selected}
            onClick={() => openGroup(groupKey(group))} />)}
        </nav>
      </Card>
      <Card className="min-w-0 wrap-anywhere">
        <h3 ref={heading} tabIndex={-1} className="text-title-large focus-ring rounded-sm">
          {selected ? `Единица ${unitLabel(selected)}` : 'Состав семейства'}
        </h3>
        {selected ? <GroupDetails group={selected}
          showCandidates={canReadUnits && preview.canSelectUnits && !(draft.available && selected.state === 'ambiguous')}
          saved={draft.forGroup(selected)}
          typeNames={new Map(preview.schemas.map(schema => [schema.id, schema.name]))}>
          {draft.available && <DecisionActions group={selected} saved={draft.forGroup(selected)}
            disabled={save.isPending} onSave={unitId => submit([{ value: selected.value, unitId }])} />}
        </GroupDetails> : <>
          {preview.reason && <p className="text-body-medium">{preview.reason}</p>}
          {preview.schemas.length > 0 && <ul aria-label="Типы в сверке" className="list-disc space-y-1 ps-5">
            {preview.schemas.map(schema => <li key={schema.id}>{schema.name}</li>)}
          </ul>}
          {preview.rootId && preview.groups.length === 0 && <output className="block">Текстовых единиц для сверки нет.</output>}
          {draft.batchCount > 0 && <Button variant="tonal" loading={save.isPending}
            onClick={() => submit(draft.batch.map(group => ({ value: group.value, unitId: group.candidates[0].id })))}>
            Подтвердить однозначные замены ({draft.batchCount})
          </Button>}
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

function GroupDetails({ group, typeNames, showCandidates, saved, children }: Readonly<{
  group: TransitionUnitGroup;
  typeNames: ReadonlyMap<string, string>;
  showCandidates: boolean;
  saved: readonly TransitionDecision[];
  children?: ReactNode;
}>) {
  const { cards, nameCounts } = groupCards(group.cards);
  const savedByCard = new Map(saved.map(decision => [decision.cardId, decision.unitId]));
  const candidateNames = new Map(group.candidates.map(candidate => [candidate.id, candidate.name]));
  const decisionLabel = (cardId: string) => {
    const unitId = savedByCard.get(cardId);
    if (unitId === undefined) return 'Требует решения';
    if (unitId === null) return 'В черновике: создание единицы';
    return `В черновике: ${candidateNames.get(unitId) || unitId}`;
  };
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
        {saved.length > 0 && <div className="text-body-small text-on-surface-variant">{decisionLabel(card.id)}</div>}
      </li>)}
    </ul>
    {showCandidates && group.candidates.length > 0 && <>
      <h4 className="text-title-medium">Совпадения в справочнике</h4>
      <ul className="list-disc space-y-1 ps-5">
        {group.candidates.map(candidate => <li key={candidate.id}>{candidate.name || candidate.id}</li>)}
      </ul>
    </>}
    {children}
  </>;
}

function DecisionActions({ group, saved, disabled, onSave }: Readonly<{
  group: TransitionUnitGroup;
  saved: TransitionDecision[];
  disabled: boolean;
  onSave: (unitId: string | null) => void;
}>) {
  const complete = saved.length === group.cards.length;
  const unitId = saved[0]?.unitId;
  const selection = complete && saved.every(decision => decision.unitId === unitId) ? unitId : undefined;
  return <>
    {saved.length > 0 && <p className="text-body-small">Сохранено в черновике: {saved.length} из {group.cards.length}</p>}
    {group.state === 'ambiguous' && <RadioGroup
      label={saved.length > 0 && !complete ? 'Выбрать единицу для оставшихся карточек' : 'Связать с записью справочника'}
      items={group.candidates.map(candidate => ({ value: candidate.id, label: candidate.name || candidate.id, description: candidate.id }))}
      value={selection ?? undefined} disabled={disabled} confirm onChange={onSave} />}
    {group.state === 'unique' && !complete && <Button variant="tonal" loading={disabled}
      onClick={() => onSave(group.candidates[0].id)}>Подтвердить замену</Button>}
    {group.state === 'missing' && <>
      <p className="text-body-small">{complete
        ? `Создание единицы «${group.value.trim()}» согласовано для применения.`
        : `При применении можно создать единицу «${group.value.trim()}».`}</p>
      <Button variant="tonal" disabled={disabled || complete} onClick={() => onSave(null)}>
        {complete ? 'Создание согласовано' : 'Согласовать создание'}
      </Button>
    </>}
  </>;
}
