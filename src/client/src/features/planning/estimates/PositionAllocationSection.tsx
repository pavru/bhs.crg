import { useEffect, useRef, useState } from 'react';
import { isAxiosError } from 'axios';
import { useUnitNames } from '@/shared/api/planningEstimates';
import {
  type PositionFactSummary, type PositionFactView, type PositionProgressRow,
  usePositionAllocation, useSavePositionAllocation,
} from '@/shared/api/planningPositionProgress';
import { formatDate, formatNumber, formatQuantityUnit } from '@/shared/format/format';
import { useLocale } from '@/shared/hooks/useLocale';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { LeaveGuard } from '@/shared/ui/LeaveGuard';
import { useGuardedLeave } from '@/shared/ui/NavigationGuard';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { TextField } from '@/shared/ui/TextField';
import { apiError, isConflict } from '@/shared/utils/apiError';
import { parseNumber } from '@/shared/utils/parseNumber';

interface SectionProps {
  panelId: string;
  sourceName: string;
  site: string;
  row: PositionProgressRow;
  originalFacts: PositionFactSummary[];
  editable: boolean;
  onClose: () => void;
}

const sectionName = (fact: PositionFactSummary) =>
  fact.sectionName ?? (fact.sectionId === null ? 'Стройка в целом' : 'Раздел недоступен');
const factLabel = (fact: PositionFactSummary) =>
  `${formatDate(fact.date)} · ${fact.shift === 'night' ? 'ночная смена' : 'дневная смена'} · ${sectionName(fact)}`;
const initialFact = (facts: PositionFactSummary[]) => facts.find(fact => fact.state !== 'distributed') ?? facts[0];

export function PositionAllocationSection({ panelId, sourceName, site, row, originalFacts, editable, onClose }: SectionProps) {
  const [picked, setPicked] = useState(() => initialFact(row.facts.length > 0 ? row.facts : originalFacts));
  const [busy, setBusy] = useState(false);
  const title = useRef<HTMLHeadingElement>(null);
  const leave = useGuardedLeave();
  // Смена факта может убрать текущую запись из строки. Форма остаётся доступна для чтения набранного.
  const facts = row.facts.some(fact => picked.key === fact.key) ? row.facts : [picked, ...row.facts];
  const units = useUnitNames(facts.flatMap(fact => fact.unitId ? [fact.unitId] : []));
  useEffect(() => {
    title.current?.focus({ preventScroll: true });
    title.current?.scrollIntoView?.({ block: 'nearest' });
  }, []);

  return <section id={panelId} aria-labelledby={`${panelId}-title`} className="space-y-3 rounded-lg bg-surface p-3 text-left">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 ref={title} tabIndex={-1} id={`${panelId}-title`} className="text-title-medium focus-ring">
        Разноска факта · {sourceName}
      </h3>
      <Button variant="text" disabled={busy} onClick={() => leave(onClose)}>Вернуться к смете</Button>
    </div>
    {facts.length > 1 && <Select label="Принятый объём" value={picked.key} disabled={busy}
      onValueChange={key => {
        const next = facts.find(fact => fact.key === key);
        if (next && key !== picked.key) leave(() => setPicked(next));
      }}>
      {facts.map(fact => <SelectItem key={fact.key} value={fact.key}>
        {factLabel(fact)} · {formatQuantityUnit(fact.accepted, fact.unitId ? units.get(fact.unitId) : undefined, 4)}
        {fact.state === 'missing-source' ? ' · адресный факт' : ''}
      </SelectItem>)}
    </Select>}
    <AllocationEditor key={picked.key} site={site} factKey={picked.key} editable={editable}
      buttonsBusy={setBusy} onCleared={onClose} />
  </section>;
}

interface Draft {
  version: string;
  edits: Record<string, string>;
}

// Рабочий объём хранится с четырьмя дробными знаками. Сумма 0,1 и 0,2 не должна превышать 0,3.
const roundVolume = (value: number) => Math.round(value * 10_000) / 10_000;

function draftValues(view: PositionFactView, edits: Draft['edits'], locale: string) {
  const previous = new Map(view.previous.map(part => [part.assignmentId, part.volume]));
  const targets = view.targets.filter(target => target.editable);
  const values = targets.map(target => {
    const saved = previous.get(target.assignmentId);
    const text = edits[target.assignmentId] ?? (saved === undefined ? '' : formatNumber(saved, 4));
    const volume = text.trim() === '' ? 0 : parseNumber(text, locale);
    const valid = volume !== null && volume >= 0 && volume < 1e12 && roundVolume(volume) === volume;
    return { target, text, volume, valid };
  });
  const protectedParts = view.targets.filter(target => !target.editable)
    .map(target => previous.get(target.assignmentId) ?? 0);
  const total = roundVolume(values.reduce((sum, item) => sum + (item.valid ? item.volume ?? 0 : 0), 0)
    + protectedParts.reduce((sum, value) => sum + value, 0));
  return { values, total, previous };
}

function AllocationEditor({ site, factKey, editable, buttonsBusy, onCleared }: {
  site: string;
  factKey: string;
  editable: boolean;
  buttonsBusy: (busy: boolean) => void;
  onCleared: () => void;
}) {
  const query = usePositionAllocation(site, factKey);
  const write = useSavePositionAllocation(site, factKey);
  const [locale] = useLocale();
  const [draft, setDraft] = useState<Draft | null>(null);
  const [refused, setRefused] = useState<string | null>(null);
  const [conflict, setConflict] = useState(false);
  const [saved, setSaved] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const view = query.data;
  const unitId = view?.fact.unitId;
  const unit = useUnitNames(unitId ? [unitId] : []).get(unitId ?? '');
  const busy = write.isPending || refreshing;
  const quantity = (amount: number) => formatQuantityUnit(amount, unit, 4);
  const changes = draft?.edits ?? {};
  const versionChanged = !!draft && draft.version !== view?.version;
  const blocked = conflict || versionChanged || query.isError;
  const guard = <LeaveGuard active={draft !== null || write.isPending} saving={write.isPending}
    message="В разноске факта есть несохранённые изменения." />;
  const cleared = saved && isAxiosError(query.error) && query.error.response?.status === 404;
  useEffect(() => { if (cleared) onCleared(); }, [cleared, onCleared]);

  async function refresh() {
    setRefreshing(true);
    buttonsBusy(true);
    try {
      const current = await query.refetch();
      if (!current.isSuccess) return;
      const version = current.data.version;
      setDraft(existing => existing ? { ...existing, version } : null);
      setConflict(false);
      setRefused(null);
    } finally {
      setRefreshing(false);
      buttonsBusy(false);
    }
  }

  if (cleared) return <StatusText tone="success">Разноска сохранена</StatusText>;
  if (!view) return <>
    {guard}
    {query.isError
      ? <Banner tone="error" actions={[{ label: 'Перечитать факт', onClick: () => void refresh() }]}>
        {apiError(query.error, 'Не удалось прочитать разноску')}
      </Banner>
      : <p role="status" className="text-body-medium text-on-surface-variant">Читаем разноску факта…</p>}
  </>;

  const { values, total, previous } = draftValues(view, changes, locale);
  const byId = new Map(values.map(value => [value.target.assignmentId, value]));
  const unavailable = Object.keys(changes).filter(id => !byId.has(id));
  const remaining = roundVolume(view.fact.accepted - total);
  const dirty = values.some(({ target, valid, volume }) => !valid || (previous.get(target.assignmentId) ?? 0) !== volume);
  const canSave = editable && !busy && !blocked && !query.isFetching && unavailable.length === 0
    && (dirty || view.fact.state === 'stale') && remaining >= 0 && values.every(value => value.valid);

  function change(id: string, value: string) {
    setDraft({ version: draft?.version ?? view!.version, edits: { ...changes, [id]: value } });
    setSaved(false);
    setRefused(null);
  }

  async function save(unitId: string | null, version: string) {
    if (!canSave) return;
    buttonsBusy(true);
    setRefused(null);
    setSaved(false);
    try {
      const parts = values.flatMap(({ target, volume }) => volume !== null && volume > 0
        ? [{ assignmentId: target.assignmentId, volume }] : []);
      await write.mutateAsync({ unitId, version, parts });
      setDraft(null);
      setSaved(true);
    } catch (error) {
      setRefused(apiError(error, 'Не удалось сохранить разноску'));
      if (isConflict(error)) setConflict(true);
    } finally {
      buttonsBusy(false);
    }
  }

  return <div className="space-y-3">
    {guard}
    <div className="flex flex-wrap items-baseline justify-between gap-2">
      <p className="text-body-medium text-on-surface-variant">{factLabel(view.fact)}</p>
      <p className="text-title-medium tabular-nums">Принято {quantity(view.fact.accepted)}</p>
    </div>
    {(blocked || refused) && <Banner tone={blocked ? 'warning' : 'error'}
      actions={blocked ? [{ label: 'Перечитать факт', onClick: () => void refresh(), loading: refreshing }] : []}>
      {refused ?? (query.isError ? apiError(query.error, 'Не удалось перечитать факт') : 'Факт или разноска изменились.')}
      {blocked && draft && ' Набранные объёмы сохранены в форме.'}
    </Banner>}
    {view.fact.state === 'missing-source' && <StatusText tone="warning">Требуется восстановить связь с работой графика</StatusText>}
    {view.fact.state === 'stale' && <Banner tone="warning">Факт изменился. Сохранённые части ждут сверки и пока не зачтены.</Banner>}
    {unavailable.length > 0 && <Banner tone="warning" actions={[{
      label: 'Убрать недоступные правки',
      onClick: () => setDraft({ version: draft!.version, edits: Object.fromEntries(
        Object.entries(changes).filter(([id]) => byId.has(id)),
      ) }),
    }]}>Строки больше недоступны для разноски. Введённые объёмы: {unavailable.map(id => changes[id] || 'пусто').join(', ')}.</Banner>}
    <div className="divide-y divide-outline-variant">
      {view.targets.map(target => {
        const value = byId.get(target.assignmentId);
        const label = `№ ${target.rowNumber} · ${target.rowName}`;
        return <div key={target.assignmentId} className="grid items-center gap-2 py-2 sm:grid-cols-[minmax(0,1fr)_12rem]">
          <div className="min-w-0">
            <p className="text-body-medium">{label}</p>
            <p className="text-body-small text-on-surface-variant">{target.estimateName} · ред. {target.revision}
              {target.plan !== null ? ` · план ${quantity(target.plan)}` : ''}</p>
          </div>
          {editable && value ? <TextField label={`Факт строки ${target.rowNumber}${unit ? `, ${unit}` : ''}`}
            value={value.text} inputMode="decimal" disabled={busy}
            error={value.valid ? undefined : 'Введите объём с точностью до 4 знаков'}
            onChange={event => change(target.assignmentId, event.currentTarget.value)} />
            : <span className="text-body-medium tabular-nums">{quantity(previous.get(target.assignmentId) ?? 0)}</span>}
        </div>;
      })}
      {view.previous.filter(part => !view.targets.some(target => target.assignmentId === part.assignmentId)).map(part =>
        <p key={part.assignmentId} className="py-2 text-body-medium text-on-surface-variant">
          Прежняя строка недоступна · {quantity(part.volume)}
        </p>)}
    </div>
    <div className="flex flex-wrap items-center justify-between gap-2 text-body-medium" aria-live="polite">
      <span>Зачтено {quantity(view.fact.accepted - view.fact.remaining)}</span>
      {remaining < 0 && editable ? <StatusText tone="error">Превышение на {quantity(-remaining)}</StatusText>
        : <span>Остаток к разноске {quantity(editable ? remaining : view.fact.remaining)}</span>}
    </div>
    {saved && !query.isError && view.fact.state !== 'stale' && <p role="status">
      <StatusText tone="success">Разноска сохранена</StatusText>
    </p>}
    {editable && <div className="flex flex-wrap justify-end gap-2">
      {draft && <Button variant="text" disabled={busy} onClick={() => { setDraft(null); setRefused(null); }}>Отменить правки</Button>}
      <Button variant="filled" disabled={!canSave} loading={write.isPending}
        onClick={() => void save(view.fact.unitId, draft?.version ?? view.version)}>Сохранить разноску</Button>
    </div>}
  </div>;
}
