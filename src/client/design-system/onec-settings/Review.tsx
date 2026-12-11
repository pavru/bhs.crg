import { useState } from 'react';
import { CollapsibleSection } from '@/features/settings/CollapsibleSection';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Modal } from '@/shared/ui/Modal';
import { PageHeader } from '@/shared/ui/PageHeader';
import { Select, SelectItem } from '@/shared/ui/Select';
import { SideSheet } from '@/shared/ui/SideSheet';
import { TextField } from '@/shared/ui/TextField';
import { newLocalId } from '@/shared/utils/localId';

const variants = { a: 'А · Форма в разделе', b: 'Б · Пошаговая настройка', c: 'В · Сверка в боковой панели' };
const examples = {
  ready: 'Действующее подключение', fresh: 'Первая настройка', legacy: 'Перенос из OnecOData',
  lost: 'Пароль недоступен', restored: 'После восстановления', empty: 'Пустой снимок',
};
const results = {
  ok: 'Успех', denied: 'Нет прав на чтение', auth: 'Ошибка входа', tls: 'Ошибка сертификата',
  conflict: 'Конфликт при записи', rejected: 'Отказ при сохранении',
};
const operations = {
  setup: 'Настроить подключение', edit: 'Изменить реквизиты', replace: 'Заменить базу',
  restore: 'Вернуться к прежней базе', migrate: 'Перенести настройки',
};
type Operation = keyof typeof operations;
type Base = { name: string; id: string; snapshot: string };
const primary = { name: 'Основная', id: 'd8c213a2-9973-4fbd-88d5-039e532df015', snapshot: 'Снимок от 10 декабря · 2 460 позиций · 814 сопоставлений' };
const former = { name: 'Филиал', id: 'f38c9d77-d418-487e-9881-98651cfa8141', snapshot: 'Снимок от 5 ноября · 930 позиций · 328 сопоставлений' };
const publication = 'https://erp.example.test/unf/odata/standard.odata/';
const blank = { url: '', login: '', local: false };
const buttons = 'flex flex-wrap items-center gap-2';
const muted = 'text-body-small text-on-surface-variant';
const box = 'rounded-md bg-surface-container p-3 space-y-1 text-body-medium';

function Choice({ label, value, options, change }: {
  label: string; value: string; options: Record<string, string>; change: (key: string) => void;
}) {
  return <Select density="dense" label={label} value={value} onValueChange={change}>
    {Object.entries(options).map(([key, name]) => <SelectItem key={key} value={key}>{name}</SelectItem>)}
  </Select>;
}

export function Review({ params }: { params: URLSearchParams }) {
  const [page, setPage] = useState(params.get('page') ?? 'a');
  const [sample, setSample] = useState(params.get('scenario') ?? 'ready');
  const [result, setResult] = useState(params.get('result') ?? 'ok');
  const [reset, setReset] = useState(0);
  return <div className="min-h-screen bg-surface text-on-surface">
    <aside className="border-b border-outline-variant bg-surface-container-low px-4 py-3">
      <div className="mx-auto grid max-w-5xl items-center gap-3 sm:grid-cols-2 lg:grid-cols-[1fr_1fr_1fr_auto]">
        <Choice label="Макет" value={page} options={variants} change={setPage} />
        <Choice label="Исходное состояние" value={sample} options={examples} change={setSample} />
        <Choice label="Ответ сервера" value={result} options={results} change={setResult} />
        <Button onClick={() => { setResult('ok'); setReset(reset + 1); }}>Сбросить</Button>
      </div>
      <p className={muted + ' mx-auto mt-2 max-w-5xl'}>Демонстрация без связи с 1С. Используйте вымышленные реквизиты.</p>
    </aside>
    <main className="mx-auto max-w-3xl space-y-5 px-4 py-4 sm:px-6">
      <PageHeader title="Параметры системы" />
      <CollapsibleSection title="Поиск и распознавание" defaultOpen={false}>Раздел вне макета</CollapsibleSection>
      <Connection key={[page, sample, reset].join('-')} page={page} sample={sample} result={result} />
      <CollapsibleSection title="Почта" defaultOpen={false}>Раздел вне макета</CollapsibleSection>
    </main>
  </div>;
}

function Summary({ base }: { base: Base }) {
  return <>
    <p className="text-title-small">{base.name} · УНФ</p>
    <p className={muted + ' break-all'}>{base.id}</p>
    <p className="text-body-medium">{base.snapshot}</p>
  </>;
}

function Connection({ page, sample, result }: { page: string; sample: string; result: string }) {
  const inline = page === 'a', wizard = page === 'b';
  const fresh = sample === 'fresh';
  const [current, setCurrent] = useState<Base | null>(fresh ? null : sample === 'empty'
    ? { ...primary, snapshot: 'Снимок от 10 декабря · 0 позиций · 0 сопоставлений' } : primary);
  const [past, setPast] = useState<Base[]>(fresh ? [] : [former]);
  const [legacy, setLegacy] = useState(sample === 'legacy');
  const [missing, setMissing] = useState(['lost', 'restored'].includes(sample));
  const [enabled, setEnabled] = useState(!fresh && sample !== 'restored');
  const [saved, setSaved] = useState(fresh || sample === 'restored' ? blank : { url: publication, login: 'odata_reader', local: false });
  const [op, setOp] = useState<Operation | null>(inline && !legacy ? fresh ? 'setup' : 'edit' : null);
  const [target, setTarget] = useState('');
  const [draft, setDraft] = useState(saved);
  const [password, setPassword] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [checked, setChecked] = useState(false);
  const [error, setError] = useState('');
  const [note, setNote] = useState('');
  const [step, setStep] = useState(1);
  const previous = past.find(x => x.id === target);
  const addressChanged = op === 'edit' && draft.url !== saved.url;
  const needsPassword = missing || (op !== 'edit' && op !== 'migrate') || addressChanged || draft.login !== saved.login;
  const transfer = op === 'migrate';
  const http = draft.url.toLowerCase().startsWith('http:');
  const title = op ? operations[op] : '';
  const review = wizard && (step === 2 || transfer);
  const status = !current ? 'Не настроено' : enabled ? 'Включено' : 'Выключено';
  const consequence = op === 'replace' ? 'Прежние снимок, история и сопоставления останутся у базы «' + current?.name + '». Новая база начнёт работу без снимка и связей.'
    : op === 'restore' ? 'Вернутся снимок, история и сопоставления выбранной базы. Данные текущей базы сохранятся отдельно.'
    : transfer ? 'Приложение сохранит пароль в зашифрованном виде. Состояние обмена, идентификатор базы, снимок и сопоставления сохранятся.'
    : addressChanged ? 'Проверка УНФ не определяет, какая это база. Снимок и сопоставления останутся привязаны к прежней базе.'
    : '';
  const agreement = op === 'replace' ? 'Подключаю другую базу с новым идентификатором'
    : op === 'restore' ? 'Реквизиты относятся к выбранной прежней базе'
    : transfer ? 'Передаю управление подключением приложению'
    : 'Адрес относится к той же базе «' + current?.name + '»';

  function invalidate() {
    setChecked(false); setError(''); setNote(''); setConfirmed(false);
  }

  function begin(next: Operation | null, settings = saved) {
    invalidate(); setStep(1); setTarget(''); setPassword('');
    setDraft(next === 'replace' || next === 'restore' ? blank : settings);
    setOp(next);
  }
  function cancel() {
    begin(inline && !legacy ? current ? 'edit' : 'setup' : null);
  }
  function validate(write: boolean) {
    if (op === 'restore' && !previous) return 'Выберите прежнюю базу.';
    if (!/^https?:\/\/[^/?#@\s]+\/([^?#\s]*\/)?odata\/standard\.odata\/$/i.test(draft.url) || !URL.canParse(draft.url))
      return 'Укажите корень стандартного OData без учётных данных, параметров и фрагмента.';
    if (http && !draft.local) return 'Разрешите локальный HTTP или укажите HTTPS.';
    if (http && !/^(localhost|(?:127|10)\.\d+\.\d+\.\d+|192\.168\.\d+\.\d+|172\.(1[6-9]|2\d|3[01])\.\d+\.\d+|\[::1\])$/i.test(new URL(draft.url).hostname))
      return 'В макете для HTTP используйте адрес петли или частный IPv4.';
    if (!draft.login.trim()) return 'Укажите логин 1С.';
    if (needsPassword && !password) return 'Введите пароль для этих реквизитов.';
    if (write && result === 'conflict') return 'Другой администратор изменил настройку. Откройте актуальные данные перед повтором.';
    if (result === 'denied') return 'Метаданные УНФ доступны. Нет права на чтение номенклатуры.';
    if (result === 'auth' || (write && result === 'rejected')) return '1С отклонила учётные данные. Проверьте логин и пароль.';
    if (result === 'tls') return 'Сертификат публикации не прошёл проверку. Проверьте адрес и цепочку доверия.';
    return '';
  }
  function check() {
    const message = validate(false);
    setNote(''); setError(message); setChecked(!message);
    if (!message && wizard) setStep(2);
  }
  function save() {
    const message = validate(true);
    if (message) {
      setError(message + ' Настройки не изменены.'); setChecked(false);
      if (!transfer) setStep(1);
      return;
    }
    const changeBase = op === 'replace' || op === 'restore' || op === 'setup';
    if (changeBase) {
      if (current) setPast([current, ...past.filter(x => x.id !== target)]);
      setCurrent(previous ?? { name: new URL(draft.url).hostname, id: newLocalId(), snapshot: 'Снимок ещё не получен' });
      setEnabled(false);
    }
    setMissing(false); setLegacy(false); setSaved(draft);
    begin(inline ? 'edit' : null, draft);
    setNote(transfer ? 'Перенос завершён. Переменные подключения OnecOData можно удалить из конфигурации сервера.'
      : changeBase ? 'Подключение сохранено. Для обновлений включите обмен.' : 'Реквизиты проверены и сохранены.');
  }

  const [toggleError, setToggleError] = useState('');
  function toggle() {
    const failure = result === 'conflict' ? 'Параметры изменились. Откройте актуальные данные.'
      : !enabled && result !== 'ok' ? 'Проверка сохранённого подключения не пройдена. Обмен остаётся выключенным.' : '';
    setToggleError(failure);
    setNote('');
    if (failure) return;
    setEnabled(!enabled);
    setNote(enabled ? 'Обновления выключены. Снимок и сопоставления сохранены.' : 'Подключение проверено. Обмен включён.');
  }
  const credentials = <div className="space-y-4">
    {op === 'restore' && <>
      <Choice label="Прежняя база" value={target} options={Object.fromEntries(past.map(b => [b.id, b.name + ' · ' + b.id.slice(0, 8)]))}
        change={id => { begin('restore'); setTarget(id); }} />
      {previous && <div className={box}><Summary base={previous} /></div>}
    </>}
    <TextField label="Адрес стандартного OData" value={draft.url} placeholder={publication}
      hint="Корень публикации УНФ заканчивается на /odata/standard.odata/"
      onChange={e => { invalidate(); setDraft({ ...draft, url: e.target.value, local: false }); }} />
    {http && <Checkbox checked={draft.local} label="Разрешить HTTP для локального стенда"
      description="Пароль передаётся открыто. Только для адреса петли или частной сети."
      onChange={local => { invalidate(); setDraft({ ...draft, local }); }} />}
    <div className={page === 'c' ? 'grid gap-4' : 'grid gap-4 sm:grid-cols-2'}>
      <TextField label="Логин 1С" value={draft.login} autoComplete="off"
        onChange={e => { invalidate(); setDraft({ ...draft, login: e.target.value }); }} />
      <TextField label="Пароль" type="password" autoComplete="new-password" value={password}
        hint={needsPassword ? 'Введите пароль заново' : password ? 'Заменит сохранённый после проверки' : 'Сохранён. Заполните для замены'}
        onChange={e => { invalidate(); setPassword(e.target.value); }} />
    </div>
  </div>;
  const form = <div className="space-y-4 text-body-medium">
    {wizard && !transfer && <p className="text-label-large text-primary">
      {review ? '2 из 2 · Подтверждение' : '1 из 2 · Реквизиты УНФ'}
    </p>}
    {page === 'c' && current && <div className={box}>
      <p className={muted}>Сейчас · {status}</p>
      <Summary base={current} />
      <p className="break-all">{saved.url}</p><p>{saved.login}</p>
    </div>}
    {page === 'c' && !transfer && <p className="text-title-small text-primary">После сохранения · {op === 'edit' ? status : 'Выключено'}</p>}
    {transfer || review ? <div className={box}>
      {previous && <Summary base={previous} />}
      <p className={muted}>{transfer ? 'Конфигурация сервера · OnecOData' : 'Проверенные реквизиты · УНФ'}</p>
      <p className="break-all">{draft.url}</p>
      <p className="break-all">{draft.login} · {transfer ? 'Пароль задан на сервере' : password ? 'Новый пароль' : 'Сохранённый пароль'}</p>
    </div> : credentials}
    {(!wizard || review) && consequence && <div className="space-y-3">
      <p>{consequence}</p>
      <Checkbox checked={confirmed} onChange={setConfirmed} label={agreement} />
    </div>}
    {error && <Banner tone="error">{error}</Banner>}
    {checked && <Banner tone="success">Профиль УНФ подходит. Обязательные справочники доступны для чтения. Снимок не обновлялся.</Banner>}
    <div className={buttons}>
      {(!review || transfer) && <Button variant={wizard && !transfer ? 'filled' : 'outlined'} onClick={check}>
        {wizard && !transfer ? 'Проверить и продолжить' : 'Проверить'}
      </Button>}
      {(!wizard || review) && <Button variant="filled" disabled={!!consequence && !confirmed} onClick={save}>
        {transfer ? 'Перенести' : op === 'replace' ? 'Заменить базу' : op === 'restore' ? 'Вернуть базу' : 'Сохранить'}
      </Button>}
      {review && !transfer && <Button onClick={() => setStep(1)}>Назад</Button>}
      <Button onClick={cancel}>{inline && (op === 'edit' || op === 'setup') ? 'Сбросить правки' : 'Отмена'}</Button>
    </div>
  </div>;

  const start = (kind: Operation) => <Button variant={kind === 'replace' || kind === 'restore' ? 'text' : 'filled'}
    onClick={() => { setToggleError(''); begin(kind); }}>{operations[kind]}</Button>;
  const overview = !inline || op === 'edit' || !op;
  return <CollapsibleSection title="Подключение к 1С" right={
    <span className={enabled ? 'text-label-large text-success' : 'text-label-large text-on-surface-variant'}>{status}</span>
  }>
    {note && <Banner tone="success">{note}</Banner>}
    {toggleError && <Banner tone="error">{toggleError}</Banner>}
    {missing && <Banner tone="warning">{sample === 'restored'
      ? 'Снимок восстановлен. Введите реквизиты и отдельно включите обмен.'
      : 'Не удалось расшифровать пароль. Введите его заново.'}</Banner>}
    {current ? <>
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0 space-y-1">
          <Summary base={current} />
          {!inline && !legacy && saved.url && <p className={muted + ' break-all'}>{saved.url} · {saved.login}</p>}
        </div>
        {overview && (enabled || !missing) && <Button variant="outlined" onClick={toggle}>
          {enabled ? 'Выключить обмен' : 'Включить обмен'}
        </Button>}
      </div>
      {legacy && <Banner tone="info">Приложение использует настройки сервера OnecOData. Для правки перенесите их в параметры системы.</Banner>}
    </> : <p className="text-body-medium">Подключите одну базу 1С УНФ для чтения номенклатуры.</p>}
    {inline && op && <>
      {op !== 'edit' && op !== 'setup' && <h3 className="text-title-small">{title}</h3>}
      {form}
    </>}
    {overview && <div className={buttons + (inline && !legacy ? ' border-t border-outline-variant pt-3' : '')}>
      {legacy ? start('migrate') : !current ? start('setup') : <>
        {!inline && start('edit')}
        {start('replace')}
        {page !== 'c' && past.length > 0 && start('restore')}
      </>}
    </div>}
    {page === 'c' && !legacy && past.length > 0 && <div className="space-y-2 border-t border-outline-variant pt-3">
      <h3 className="text-title-small">Ранее подключённые базы</h3>
      <p className={muted}>Эти базы отключены. Для возврата потребуются адрес, логин и пароль.</p>
      <div className="divide-y divide-outline-variant">
        {past.map(base => <div key={base.id} className="flex flex-wrap items-center justify-between gap-2 py-2">
          <div className="min-w-0 space-y-1"><Summary base={base} /></div>
          <Button onClick={() => { begin('restore'); setTarget(base.id); }}>Вернуться</Button>
        </div>)}
      </div>
    </div>}
    {wizard && <Modal open={!!op} onOpenChange={open => { if (!open) cancel(); }} title={title} nothingToLose>{form}</Modal>}
    {page === 'c' && <SideSheet variant="modal" open={!!op} title={title} onClose={cancel}>{form}</SideSheet>}
  </CollapsibleSection>;
}
