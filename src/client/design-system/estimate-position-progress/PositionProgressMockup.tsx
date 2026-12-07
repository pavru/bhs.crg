import { useState } from 'react';
import { formatQuantity } from '@/shared/format/format';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { ListItem, LIST_CONTAINER } from '@/shared/ui/ListItem';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatusText } from '@/shared/ui/StatusText';
import { TextField } from '@/shared/ui/TextField';

type Variant = 'a' | 'b' | 'c';
const names: Record<Variant, string> = {
  a: 'А · Диалог из строки',
  b: 'Б · Секция в карточке',
  c: 'В · Очередь и детали',
};
const rows = [
  { id: '18', name: 'Монтаж профиля · рамы', plan: 42, estimate: '0,7 т' },
  { id: '24', name: 'Монтаж профиля · кронштейны', plan: 18, estimate: '0,3 т' },
];
type Row = typeof rows[number];
type Parts = Record<string, string>;
const quantity = (text: string) => Number(text.trim().replace(',', '.'));
const metres = (amount: number) => `${formatQuantity(amount)} м`;

export function PositionProgressMockup({ variant }: { variant: Variant }) {
  const [picked, setPicked] = useState<Row | null>(null);
  const [accepted, setAccepted] = useState(21);
  const [saved, setSaved] = useState<Parts>({});
  const [draft, setDraft] = useState<Parts>({});
  const [stale, setStale] = useState(false);
  const total = Object.values(draft).reduce((sum, text) => sum + quantity(text), 0);
  const credited = stale ? {} : saved;
  const creditedTotal = Object.values(credited).reduce((sum, text) => sum + quantity(text), 0);
  const dirty = rows.some(row => (saved[row.id] ?? '') !== (draft[row.id] ?? ''));
  const valid = rows.every(row => /^\d{0,8}([,.]\d{0,4})?$/.test(draft[row.id] ?? ''))
    && Number.isFinite(total) && total <= accepted;

  function open(row: Row) {
    if (!picked) setDraft(saved);
    setPicked(row);
  }

  function save() {
    if (!valid) return;
    setSaved(draft);
    setStale(false);
  }

  function correctFact() {
    setAccepted(15);
    setStale(Object.keys(saved).length > 0);
  }

  const columns: DataGridColumn<Row>[] = [
    { key: 'id', label: '№', cell: row => row.id },
    { key: 'name', label: 'Строка сметы', rowHeader: true, wrap: true, cell: row => row.name },
    { key: 'estimate', label: 'По смете', cell: row => row.estimate },
    { key: 'plan', label: 'План работы', cell: row => metres(row.plan) },
    { key: 'fact', label: 'Выполнение', cell: row => {
      const actual = quantity(credited[row.id] ?? '');
      return stale ? <StatusText tone="warning">На сверке</StatusText>
        : actual > 0 ? `${metres(actual)} · ${formatQuantity(Math.round(actual / row.plan * 1000) / 10)}%`
          : <StatusText tone="neutral">Ждёт разноски</StatusText>;
    } },
    { key: 'action', label: 'Факт', cell: row => <Button variant={picked?.id === row.id ? 'tonal' : 'text'}
      aria-label={`Разнести факт по строке ${row.id}`} onClick={() => open(row)}>Разнести факт</Button> },
  ];

  const editor = <div className="space-y-4">
    <div className="flex flex-wrap items-baseline justify-between gap-2">
      <p className="text-body-medium text-on-surface-variant">Корпус 1 · 7 декабря · дневная смена</p>
      <p className="text-title-medium tabular-nums">Принято {metres(accepted)}</p>
    </div>
    {stale && <div role="status"><StatusText tone="warning">
      Факт исправлен с 21 до 15 м. Проверьте прежние части и подтвердите новое распределение.
    </StatusText></div>}
    <div className="divide-y divide-outline-variant">
      {rows.map(row => <div key={row.id}
        className="grid items-center gap-2 py-3 sm:grid-cols-[minmax(0,1fr)_10rem]">
        <div>
          <p className="text-body-large">№ {row.id} · {row.name}</p>
          <p className="text-body-medium text-on-surface-variant">План {metres(row.plan)}</p>
        </div>
        <TextField label={`Факт строки ${row.id}, м`} inputMode="decimal" value={draft[row.id] ?? ''}
          onChange={event => {
            const value = event.currentTarget.value;
            setDraft(parts => ({ ...parts, [row.id]: value }));
          }} />
      </div>)}
    </div>
    <div className="flex flex-wrap items-center justify-between gap-2 text-body-medium" aria-live="polite">
      <span>Зачтено {metres(creditedTotal)}</span>
      {valid ? <span className="font-medium">Остаток к разноске {metres(accepted - total)}</span>
        : <StatusText tone="error">{total > accepted ? `Превышение на ${metres(total - accepted)}` : 'Проверьте объёмы'}</StatusText>}
    </div>
    <Button variant="text" disabled={accepted === 15} onClick={correctFact}>Проверить исправление до 15 м</Button>
  </div>;
  const saveAction = (modal: boolean) => modal
    ? <ModalPrimary disabled={!valid || (!dirty && !stale)} onClick={save}>Сохранить разноску</ModalPrimary>
    : <Button variant="filled" disabled={!valid || (!dirty && !stale)} onClick={save}>Сохранить разноску</Button>;
  const sheet = picked && <Card title={`Распределение факта · строка ${picked.id}`} actions={<>
    <Button variant="text" onClick={() => setPicked(null)}>Вернуться к смете</Button>
    {saveAction(false)}
  </>}>{editor}</Card>;

  return <main className="mx-auto max-w-screen-xl space-y-4 p-4 text-on-surface md:p-6">
    <PageHeader title="Выполнение сметы" subtitle="ЛСР · Металлоконструкции · редакция 3" />
    <nav aria-label="Варианты компоновки" className="flex flex-wrap gap-1">
      {Object.entries(names).map(([id, title]) =>
        <a key={id} href={`?page=${id}${document.documentElement.dataset.theme === 'dark' ? '&theme=dark' : ''}`}
          aria-current={id === variant ? 'page' : undefined}
          className={`focus-ring rounded-full px-3 py-2 text-label-large ${id === variant
            ? 'bg-secondary-container text-on-secondary-container' : 'text-primary'}`}>{title}</a>)}
    </nav>
    {variant === 'b' && picked ? <div className="space-y-2">
      {rows.map(row => <section key={row.id} className="space-y-2">
        <DataGrid rows={[row]} columns={columns} rowKey={item => item.id} density="compact" />
        {picked.id === row.id && sheet}
      </section>)}
    </div> : <DataGrid rows={rows} columns={columns} rowKey={row => row.id} density="compact" />}
    {variant === 'a' && <Modal open={!!picked} onOpenChange={value => { if (!value) setPicked(null); }}
      wide title={`Распределение факта · строка ${picked?.id ?? ''}`}
      isDirty={dirty} footer={<><ModalExit>Вернуться к смете</ModalExit>{saveAction(true)}</>}>{editor}</Modal>}
    {variant === 'c' && picked && <div className="grid items-start gap-4 md:grid-cols-[minmax(16rem,1fr)_2fr]">
      <Card title="Работы к разноске" flush>
        <div className={LIST_CONTAINER}>
          <ListItem headline="Монтаж профиля" supporting="Корпус 1 · дневная смена" selected
            trailing={metres(accepted - creditedTotal)} onClick={() => open(picked)} />
        </div>
      </Card>
      {sheet}
    </div>}
  </main>;
}
