import { useEffect, useRef, useState } from 'react';
import { Button } from '../../src/shared/ui/Button';
import { Card } from '../../src/shared/ui/Card';
import { LinearProgress } from '../../src/shared/ui/LinearProgress';
import { RadioGroup } from '../../src/shared/ui/RadioGroup';

const steps = ['Предварительная проверка', 'Решения по единицам', 'Проверка сертификатов', 'Переход семейства'];
const key = 'bhs.unf02.wizard.v1';
const initial = {
  step: 0, bulk: false, pack: '', create: false, corrected: false, verified: false,
  changed: false, reviewed: false, archivedPack: '', coil: false, done: false,
};
type Draft = typeof initial;
type Status = 'ready' | 'loading' | 'error' | 'empty';
const packages = [
  { value: 'pack10', label: 'Упаковка по 10 штук' },
  { value: 'pack50', label: 'Упаковка по 50 штук' },
];

function readDraft(): Draft {
  try {
    return { ...initial, ...JSON.parse(sessionStorage.getItem(key) ?? '{}') };
  } catch {
    return { ...initial };
  }
}

export default function VariantA() {
  const [draft, setDraft] = useState(readDraft);
  const [status, setStatus] = useState<Status>('ready');
  const [message, setMessage] = useState('');
  const [sourceOpen, setSourceOpen] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => {
    sessionStorage.setItem(key, JSON.stringify(draft));
  }, [draft]);
  useEffect(() => () => window.clearTimeout(timer.current), []);
  function update(patch: Partial<Draft>) {
    setDraft(current => ({ ...current, ...patch }));
  }
  function focusHeading() {
    requestAnimationFrame(() => heading.current?.focus());
  }
  function go(step: number) {
    update({ step });
    setMessage('');
    focusHeading();
  }
  function check(after: () => void) {
    window.clearTimeout(timer.current);
    setStatus('loading');
    timer.current = window.setTimeout(() => {
      setStatus('ready');
      after();
      focusHeading();
    }, 750);
  }
  const changedRows = draft.changed && draft.reviewed;
  const unitReady = draft.bulk && !!draft.pack && draft.create &&
    (!changedRows || (!!draft.archivedPack && draft.coil));
  const cardCount = changedRows ? 9 : 8;

  function apply() {
    check(() => {
      if (draft.changed && !draft.reviewed) {
        update({ reviewed: true, step: 1 });
        setMessage('Состав семейства изменился. Проверьте две строки. Решения по остальным карточкам сохранены.');
      } else if (unitReady && draft.verified) {
        update({ done: true });
        setMessage('Переход записан в журнал.');
      }
    });
  }

  return <section className="mx-auto grid w-full max-w-3xl gap-4 text-on-surface">
    <article className="grid gap-3">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h2 tabIndex={-1} ref={heading} className="text-headline-small">
          {status === 'error' ? 'Проверка прервана' : status === 'empty' ? 'Семейство пусто' :
            draft.done ? 'Переход завершён' : steps[draft.step]}
        </h2>
        <span className="text-label-large text-primary">Шаг {draft.step + 1} из 4</span>
      </div>
      <LinearProgress label={status === 'loading' ? 'Идёт проверка' : 'Этап мастера'}
        value={status === 'loading' ? undefined : (draft.step + 1) / steps.length} />
      <p className="text-body-medium text-on-surface-variant" role="status">{status === 'loading'
        ? 'Сверяем схемы, карточки и архив…' : message || 'Номенклатура · решения сохраняются в этой вкладке'}</p>
      {status === 'error' && <Card invalid title="Не удалось прочитать архив">
        <p role="alert">Истекло время ожидания ответа. Для перехода требуется проверка архивных карточек.</p>
        <Button variant="filled" onClick={() => check(() => setMessage('Проверка возобновлена.'))}>Повторить проверку</Button>
      </Card>}
      {status === 'empty' && <Card title="Карточек для преобразования нет">
        <p>Проверены корневой тип, подтипы и архив. Семейство не содержит текстовых единиц.</p>
      </Card>}
      {status === 'ready' && !draft.done && <>
        {draft.step === 0 && <>
          <Card title="Состав семейства">
            <dl className="grid grid-cols-[1fr_auto] gap-x-3 gap-y-1">
              <dt>Номенклатура · корень</dt><dd>3 карточки</dd>
              <dt>Крепёж · подтип</dt><dd>{changedRows ? 4 : 3} карточки</dd>
              <dt>Комплекты · подтип</dt><dd>2 карточки</dd>
            </dl>
            <p>Всего {cardCount}, включая архивную карточку КР-19. Сохраняются ID, подтипы и поле «Покрытие».</p>
          </Card>
          <Card title="Что требует решения">
            <p>«шт.» — {changedRows ? 5 : 6} карточек. Для «уп.» есть два варианта. Единица «компл.» отсутствует.</p>
            <p>У двух карточек «Анкер М8» после замены единицы совпадёт ключ сертификата в общей области.</p>
          </Card>
        </>}
        {draft.step === 1 && <>
          <Card title="Однозначное совпадение">
            <p>«шт.» → Штука · {changedRows ? 5 : 6} карточек</p>
            <Button multiline variant="tonal" disabled={draft.bulk} onClick={() => update({ bulk: true })}>
              {draft.bulk ? 'Группа подтверждена' : 'Подтвердить все совпадения'}
            </Button>
          </Card>
          <Card title="Две подходящие единицы">
            <RadioGroup label="КР-21 «Шайба М8» · уп." items={packages}
              value={draft.pack || undefined} onChange={pack => update({ pack })} />
          </Card>
          <Card title="Единица отсутствует">
            <p>КТ-04 «Монтажный комплект» · компл.</p>
            <Button variant="tonal" multiline disabled={draft.create} onClick={() => update({ create: true })}>
              {draft.create ? 'Создание согласовано' : 'Согласовать создание «Комплект»'}
            </Button>
          </Card>
          {changedRows && <Card title="Изменения после проверки">
            <RadioGroup label="КР-19 · архив · «шт.» заменили на «уп.»" items={packages}
              value={draft.archivedPack || undefined} onChange={archivedPack => update({ archivedPack })} />
            <p>КР-25 · новая карточка подтипа · «бух.» → Бухта</p>
            <Button variant="tonal" disabled={draft.coil} onClick={() => update({ coil: true })}>
              {draft.coil ? 'Замена подтверждена' : 'Подтвердить «Бухта»'}
            </Button>
          </Card>}
        </>}
        {draft.step === 2 && <Card invalid={!draft.verified} title={draft.verified ? 'Коллизия устранена' : 'Совпадут ключи двух сертификатов'}>
          <p>Общая область · Анкер М8 · Штука. Единица входит в ключ материала.</p>
          <ul className="list-disc pl-5"><li>КР-14 · Анкер М8 · шт. · сертификат С-14</li>
            <li>КР-15 · Анкер {draft.verified ? 'М10' : 'М8'} · шт · сертификат С-15</li></ul>
          {!draft.verified && <>
            <Button variant="outlined" multiline onClick={() => setSourceOpen(!sourceOpen)} aria-expanded={sourceOpen}>
              {sourceOpen ? 'Скрыть исходные карточки' : 'Сверить исходные карточки'}
            </Button>
            {sourceOpen && <div className="grid gap-2">
              <p>В документе С-15 указан анкер М10. В карточке КР-15 при вводе указали М8.</p>
              <Button variant="tonal" multiline disabled={draft.corrected} onClick={() => update({ corrected: true })}>
                {draft.corrected ? 'Марка в источнике исправлена' : 'Исправить марку в учебном источнике'}
              </Button>
            </div>}
            <Button variant="tonal" multiline onClick={() => check(() => {
              update({ verified: draft.corrected });
              setMessage(draft.corrected ? 'Ключи различаются. Оба сертификата сохранены.' :
                'Повторная проверка обнаружила прежнее совпадение. Сверьте исходные карточки.');
            })}>Повторно проверить ключи</Button>
          </>}
        </Card>}
        {draft.step === 3 && <Card title="Подтверждение перехода всего семейства">
          <p>3 типа · {cardCount} карточек с учётом архива. Решения по единицам подготовлены, оба сертификата сохранены.</p>
          <p>Перед записью мастер ещё раз проверит полный состав семейства. Схема и ссылки изменятся одной операцией.</p>
        </Card>}
        <div className="flex flex-wrap items-center justify-between gap-2">
          {draft.step > 0 && <Button variant="outlined" onClick={() => go(draft.step - 1)}>Назад</Button>}
          {draft.step < 3 ? <Button variant="filled" multiline disabled={(draft.step === 1 && !unitReady) || (draft.step === 2 && !draft.verified)}
            onClick={() => go(draft.step + 1)}>{['Разобрать единицы', 'Перейти к сертификатам', 'Перейти к подтверждению'][draft.step]}</Button> :
            <Button variant="filled" multiline onClick={apply}>Проверить и применить переход</Button>}
        </div>
      </>}
      {status === 'ready' && draft.done && <Card title="Журнал перехода">
        <p>Номенклатура и два подтипа · {cardCount} карточек переведены на ссылки. Архив учтён. Сохранены две связи с сертификатами.</p>
      </Card>}
    </article>
    <details className="border-t border-outline-variant pt-3">
      <summary className="cursor-pointer text-label-large text-on-surface-variant">Состояния макета</summary>
      <div className="mt-2 flex flex-wrap gap-2">
        <Button disabled={status === 'loading'} onClick={() => check(() => setStatus('error'))}>Загрузка и отказ</Button>
        <Button disabled={status === 'loading'} onClick={() => setStatus('empty')}>Пустая выборка</Button>
        <Button disabled={status === 'loading' || draft.done || draft.changed} multiline onClick={() => {
          update({ changed: true });
          setMessage('В учебном источнике изменили архивную карточку и добавили новую. Изменения обнаружатся при подтверждении.');
        }}>Изменить состав перед записью</Button>
        <Button disabled={status === 'loading'} onClick={() => {
          setDraft({ ...initial }); setStatus('ready'); setMessage(''); setSourceOpen(false); focusHeading();
        }}>Начать заново</Button>
      </div>
    </details>
  </section>;
}
