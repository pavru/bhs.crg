import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Modal, ModalButtons, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { SideSheet } from '@/shared/ui/SideSheet';
import { TextField } from '@/shared/ui/TextField';

const params = new URLSearchParams(location.search);
const page = params.get('page');
const variant = page === 'b' || page === 'c' ? page : 'a';
const scenarios = [
  ['dormant', 'Выключенные модули'],
  ['unheld', 'Позиции без ссылок'],
  ['no-right', 'Нет права'],
  ['enabled', 'Включённый модуль'],
  ['unverified', 'Проверка не завершилась'],
  ['recount', 'Число изменилось при отправке'],
] as const;
type Scenario = typeof scenarios[number][0];

function Mockup({ scenario, unit }: { scenario: Scenario; unit: boolean }) {
  const [step, setStep] = useState<'idle' | 'confirm-delete' | 'blocked' | 'purge' | 'cleared' | 'deleted'>('idle');
  const [count, setCount] = useState('');
  const [cleared, setCleared] = useState(false);
  const [recounted, setRecounted] = useState(false);
  const name = unit ? 'м — метр' : 'Прокладка кабеля';
  const entity = unit ? 'единицу измерения' : 'вид работы';
  const positions = recounted ? 5 : 4;
  const references = scenario === 'unheld' ? 0 : recounted ? 9 : 8;
  const valid = /^[0-9]+$/.test(count) && Number(count) === positions;
  const explanation = {
    'no-right': 'Удалить позиции может пользователь с правом «Принудительное удаление записей каталога». Обратитесь к администратору.',
    enabled: 'Позиции держит включённый модуль «Планирование». Уберите ссылки в модуле и повторите удаление.',
    unverified: 'Не удалось проверить ссылки модулей. Повторите проверку позже.',
    dormant: '', unheld: '', recount: '',
  }[scenario];
  const purge = () => {
    if (!valid) return;
    if (scenario === 'recount' && !recounted) {
      setRecounted(true);
      setCount('');
      return;
    }
    setCleared(true);
    setStep('cleared');
  };
  const closePurge = () => { setCount(''); setStep('blocked'); };
  const title = 'Удалить позиции перечня работ?';
  const impact = <dl className="grid grid-cols-[1fr_auto] gap-x-6 gap-y-2 text-body-medium">
    <dt>Позиций перечня</dt><dd className="m-0 text-right font-medium tabular-nums">{positions}</dd>
    <dt>Строек</dt><dd className="m-0 text-right tabular-nums">2</dd>
    <dt>Теряемых ссылок</dt><dd className="m-0 text-right tabular-nums">{references}</dd>
    {!!references && <>
      <dt>Планирование · выключен</dt><dd className="m-0 text-right tabular-nums">{references - 2}</dd>
      <dt>Учёт работ · выключен</dt><dd className="m-0 text-right tabular-nums">2</dd>
    </>}
  </dl>;
  const form = <div className="space-y-4">
    <p className="text-body-medium">После удаления позиций можно снова удалить {entity} «{name}» обычным способом.</p>
    {impact}
    {recounted && <Banner tone="warning">Число позиций изменилось. Сверьте последствия и подтвердите заново.</Banner>}
    <TextField label="Число позиций" value={count} onChange={e => setCount(e.target.value)}
      inputMode="numeric" autoComplete="off" hint="Введите число из строки «Позиций перечня»."
      onKeyDown={e => { if (e.key === 'Enter') purge(); }} />
  </div>;
  const purgeActions = <div className="mt-4 flex flex-wrap justify-end gap-2">
    <Button variant="text" onClick={closePurge}>Отмена</Button>
    <Button danger disabled={!valid} onClick={purge}>Удалить позиции</Button>
  </div>;
  const refusal = <Banner tone="error" actions={!explanation && step === 'blocked' ? [{
    label: variant === 'b' ? 'Посмотреть последствия' : 'Удалить позиции перечня…',
    onClick: () => setStep('purge'),
  }] : undefined}>
    <strong className="block">Не удалось удалить {entity}</strong>
    На запись ссылается перечень работ. Позиций: {positions}.
    {!explanation && <span className="block">Строек: 2. Теряемых ссылок: {references}.</span>}
    {explanation && <span className="block">{explanation}</span>}
  </Banner>;

  return <section className="rounded-md border border-outline-variant bg-surface p-5">
    <h2 className="mb-4 text-title-large">{unit ? 'Единицы измерения' : 'Виды работ'}</h2>
    {step === 'deleted' ? <Banner tone="success">Запись «{name}» удалена.</Banner> : <>
      <div className="mb-4 flex flex-wrap items-center justify-between gap-3 border-b border-outline-variant pb-4">
        <span className="text-title-medium">{name}</span>
        <Button variant="outlined" danger onClick={() => setStep('confirm-delete')}>Удалить</Button>
      </div>
      {step === 'cleared' && <Banner tone="success">Удалено позиций: {positions}. Потеряно ссылок: {references}. Теперь можно удалить {entity}.</Banner>}
      {(step === 'blocked' || step === 'purge') && variant !== 'a' && refusal}
      {step === 'purge' && variant === 'c' && <div className="mt-4 rounded-md bg-surface-container-low p-4">
        <h3 className="mb-3 text-title-medium">{title}</h3>
        {form}
        {purgeActions}
      </div>}
    </>}
    <Modal open={step === 'confirm-delete'} onOpenChange={open => { if (!open) setStep('idle'); }}
      title={`Удалить ${entity}?`} nothingToLose
      footer={<ModalButtons><ModalExit>Отмена</ModalExit><ModalPrimary danger onClick={() => setStep(cleared ? 'deleted' : 'blocked')}>Удалить</ModalPrimary></ModalButtons>}>
      <p>Запись «{name}» будет удалена из справочника.</p>
    </Modal>
    {variant === 'a' && <>
      <Modal open={step === 'blocked'} onOpenChange={open => { if (!open) setStep('idle'); }}
        title="Удаление остановлено" nothingToLose>{refusal}</Modal>
      <Modal open={step === 'purge'} onOpenChange={open => { if (!open) closePurge(); }}
        title={title} isDirty={!!count}
        footer={<ModalButtons><ModalExit>Отмена</ModalExit><ModalPrimary danger disabled={!valid} onClick={purge}>Удалить позиции</ModalPrimary></ModalButtons>}>
        {form}
      </Modal>
    </>}
    {variant === 'b' && <SideSheet variant="modal" open={step === 'purge'} onClose={closePurge} title={title}>
      {form}
      {purgeActions}
    </SideSheet>}
  </section>;
}

export function PlanItemPurgeMockup() {
  const [scenario, setScenario] = useState<Scenario>('dormant');
  const [unit, setUnit] = useState(false);
  return <main className="mx-auto max-w-4xl space-y-5 p-4 sm:p-8">
    <h1 className="text-headline-medium">{
      { a: 'А · Подтверждение в отдельном окне', b: 'Б · Последствия в боковой панели', c: 'В · Подтверждение рядом с отказом' }[variant]
    }</h1>
    <div className="flex flex-wrap gap-2" aria-label="Сценарий">
      {scenarios.map(([key, label]) => <Button key={key} variant={scenario === key ? 'tonal' : 'outlined'}
        aria-pressed={scenario === key} onClick={() => setScenario(key)}>{label}</Button>)}
    </div>
    <div className="flex gap-2" aria-label="Справочник">
      <Button variant={!unit ? 'tonal' : 'outlined'} aria-pressed={!unit} onClick={() => setUnit(false)}>Вид работы</Button>
      <Button variant={unit ? 'tonal' : 'outlined'} aria-pressed={unit} onClick={() => setUnit(true)}>Единица измерения</Button>
    </div>
    <Mockup key={`${scenario}-${unit}`} scenario={scenario} unit={unit} />
  </main>;
}
