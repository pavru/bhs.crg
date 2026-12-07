import { formatQuantity } from '@/shared/format/format';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatusText } from '@/shared/ui/StatusText';
import { TabPanel, Tabs, type TabItem } from '@/shared/ui/Tabs';
import { useState } from 'react';
import { WorkTypePicker, type EditorProps } from './AssignmentFields';
import { AssignmentTable, AssignmentWizard, ListAndDetail } from './AssignmentLayouts';
import { batchRows, beginning, source, volume, type Scenario } from './model';

type Variant = 'a' | 'b' | 'c';
const variantNames: Record<Variant, string> = {
  a: 'А · Список и карточка',
  b: 'Б · Таблица назначений',
  c: 'В · Пошаговая разноска',
};
const scenarios: TabItem<Scenario>[] = [
  { value: 'row', label: 'Одна позиция' },
  { value: 'suggested', label: 'Импорт с шаблоном' },
  { value: 'batch', label: 'Массовая разноска' },
];

export function WorkAssignmentsMockup({ variant }: { variant: Variant }) {
  const [scenario, setScenario] = useState<Scenario>('row');
  return (
    <main className="mx-auto max-w-screen-xl space-y-4 p-4 text-on-surface md:p-6">
      <PageHeader title="Разноска сметной позиции" subtitle="Планирование · Локальная смета" />
      <nav aria-label="Варианты компоновки" className="flex flex-wrap gap-1">
        {Object.entries(variantNames).map(([id, name]) => (
          <a key={id} href={`?page=${id}${document.documentElement.dataset.theme === 'dark' ? '&theme=dark' : ''}`}
            aria-current={id === variant ? 'page' : undefined}
            className={`focus-ring rounded-full px-3 py-2 text-label-large ${id === variant
              ? 'bg-secondary-container text-on-secondary-container' : 'text-primary'}`}>{name}</a>
        ))}
      </nav>
      <Tabs id="estimate-assignment-preview" aria-label="Сценарии разноски" items={scenarios}
        value={scenario} onChange={setScenario} />
      <TabPanel id="estimate-assignment-preview" value={scenario}>
        <ScenarioEditor key={scenario} scenario={scenario} variant={variant} />
      </TabPanel>
    </main>
  );
}

function ScenarioEditor({ scenario, variant }: { scenario: Scenario; variant: Variant }) {
  const [assignments, setAssignments] = useState(() => beginning(scenario));
  const [primary, setPrimary] = useState<string | null>('profile');
  const [activeId, setActiveId] = useState('profile');
  const [adding, setAdding] = useState(false);
  const [remember, setRemember] = useState(true);
  const [saved, setSaved] = useState(false);
  const [skipped, setSkipped] = useState<BatchOutcome[]>([]);
  const batch = scenario === 'batch';
  const explicitRequired = assignments.some(row => row.mode === 'explicit');
  const ready = !!primary && assignments.every(row => (batch && row.mode === 'explicit') || volume(row) !== null);
  const headline = batch ? 'Раздел 2 · Металлоконструкции' : `№ ${source.number} · ${source.name}`;

  function invalidateResult() {
    setSaved(false);
    setSkipped([]);
  }

  const editor: EditorProps = {
    assignments, primary, scenario,
    onPrimary(id) { setPrimary(id); invalidateResult(); },
    onChange(id, patch) {
      setAssignments(rows => rows.map(row => row.id === id ? { ...row, ...patch } : row));
      invalidateResult();
    },
    onRemove(id) {
      const remaining = assignments.filter(row => row.id !== id);
      setAssignments(remaining);
      if (id === primary) setPrimary(remaining.length === 1 ? remaining[0].id : null);
      invalidateResult();
    },
    onAdd() { setAdding(true); },
  };

  function save() {
    if (batch) {
      setSkipped(batchRows.map(row => ({
        ...row,
        reason: row.unit !== source.unit ? `Другая единица расценки · ${row.unit}`
          : explicitRequired ? 'Нужен явный объём для этой строки' : null,
      })));
    }
    setSaved(true);
  }

  const rowStatus = <>
    {!ready && <p className="text-body-medium text-on-surface-variant">
      {primary ? 'Незавершённое сопоставление не попадёт в план и график.' : 'Укажите один основной вид работы.'}
    </p>}
    {saved && <p role="status"><StatusText tone="success">
      {remember ? 'Разноска и шаблон сохранены' : 'Разноска сохранена'}
    </StatusText></p>}
  </>;

  const result = (
    <div className="space-y-3">
      {(batch || variant === 'c') ? <section className="space-y-2 rounded-lg border border-outline-variant bg-surface p-4">
        <h2 className="mb-2 text-title-medium">{batch ? 'Результат массовой разноски' : 'Плановые объёмы'}</h2>
        {batch ? (
          <BatchSummary saved={saved} results={skipped} explicitRequired={explicitRequired} />
        ) : (
          <>
            <ul className="divide-y divide-outline-variant">
              {assignments.map(row => {
                const amount = volume(row);
                return <li key={row.id} className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1 py-2">
                  <span className="text-body-medium">{row.name}
                    {primary === row.id && <span className="text-primary"> · основной</span>}</span>
                  {amount === null ? <StatusText tone="warning">Требует ввода</StatusText>
                    : <span className="text-body-large font-medium tabular-nums">{formatQuantity(amount)} {row.unit}</span>}
                </li>;
              })}
            </ul>
            {rowStatus}
          </>
        )}
      </section> : rowStatus}
      <div className="flex flex-wrap items-center justify-between gap-3">
        <Checkbox label="Запомнить состав и способы задания объёма" checked={remember}
          onChange={value => { setRemember(value); invalidateResult(); }} />
        <Button variant="filled" onClick={save} disabled={!ready || saved}>
          {batch ? 'Применить к разделу' : 'Сохранить разноску'}
        </Button>
      </div>
    </div>
  );

  return (
    <div className="space-y-4 pt-4">
      <section aria-label="Исходная сметная позиция"
        className="flex flex-wrap items-start justify-between gap-3 rounded-lg bg-surface-container-low p-4">
        <div className="space-y-1">
          <p className="text-label-medium text-on-surface-variant">{batch ? 'Раздел ЛСР' : 'Исходная позиция ЛСР'}</p>
          <h2 className="text-title-large">{headline}</h2>
          {scenario === 'suggested' && <StatusText tone={ready ? 'neutral' : 'warning'}>
            {ready ? 'Шаблон из памяти' : 'Шаблон из памяти · требуется явный объём'}
          </StatusText>}
        </div>
        <div className="text-left sm:text-right">
          <p className="text-label-medium text-on-surface-variant">{batch ? 'Выбранная единица' : 'Объём по ЛСР'}</p>
          <p className="text-title-large tabular-nums">
            {batch ? `${source.unit} · 3 строки` : `${formatQuantity(source.volume)} ${source.unit}`}
          </p>
        </div>
      </section>
      {variant === 'a' && <ListAndDetail editor={editor} activeId={activeId} onSelect={setActiveId} />}
      {variant === 'b' && <AssignmentTable editor={editor} />}
      {variant === 'c' ? <AssignmentWizard editor={editor} result={result} /> : result}
      {adding && <WorkTypePicker used={assignments} onClose={() => setAdding(false)} onPick={picked => {
        setAssignments(rows => [...rows, { ...picked, mode: 'explicit', explicit: '', factor: '' }]);
        if (assignments.length === 0) setPrimary(picked.id);
        setActiveId(picked.id);
        setAdding(false);
        invalidateResult();
      }} />}
    </div>
  );
}

type BatchOutcome = (typeof batchRows)[number] & { reason: string | null };
const batchColumns: DataGridColumn<BatchOutcome>[] = [
  { key: 'id', label: '№', cell: row => row.id },
  { key: 'name', label: 'Позиция', rowHeader: true, wrap: true, cell: row => row.name },
  { key: 'result', label: 'Результат', wrap: true, cell: row => row.reason
    ? <span className="text-on-surface-variant">{row.reason}</span>
    : <StatusText tone="success">Сопоставлено</StatusText> },
];

function BatchSummary({ saved, results, explicitRequired }: {
  saved: boolean; results: BatchOutcome[]; explicitRequired: boolean;
}) {
  if (!saved) return <p className="text-body-medium text-on-surface-variant">{explicitRequired
    ? 'Строки, которым нужен явный объём, будут пропущены. Их можно открыть и заполнить по одной.'
    : 'В разделе будут обработаны строки в тоннах. Строки с другой единицей останутся без изменений.'}</p>;
  const skipped = results.filter(row => row.reason).length;
  return (
    <div className="space-y-2">
      <p role="status" className="text-body-medium">Сопоставлено: {results.length - skipped} · Пропущено: {skipped}</p>
      <DataGrid rows={results} columns={batchColumns} rowKey={row => row.id} density="compact" />
    </div>
  );
}
