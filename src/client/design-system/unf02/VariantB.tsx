import { useEffect, useRef, useState } from 'react';
import { Button } from '../../src/shared/ui/Button';
import { Card } from '../../src/shared/ui/Card';
import { CircularProgress } from '../../src/shared/ui/CircularProgress';
import { LIST_CONTAINER, ListItem } from '../../src/shared/ui/ListItem';
import { RadioGroup } from '../../src/shared/ui/RadioGroup';

type Topic = 'inventory' | 'batch' | 'choice' | 'missing' | 'cert' | 'archive' | 'new';
type Snapshot = {
  batch: boolean; choice: string; missing: boolean;
  sourceFixed: boolean; cert: boolean; sourceChanged: boolean; revised: boolean;
  archive: string; new: boolean; complete: boolean;
};
const initial: Snapshot = {
  batch: false, choice: '', missing: false, sourceFixed: false, cert: false,
  sourceChanged: false, revised: false, archive: '', new: false, complete: false,
};
const storageKey = 'unf02-workbench-b-v1';
function restore(): Snapshot {
  try { return { ...initial, ...JSON.parse(sessionStorage.getItem(storageKey) || '{}') }; }
  catch { return initial; }
}
const topics: Record<Topic, string> = {
  inventory: 'Состав семейства', batch: 'Однозначные замены', choice: 'Выбор единицы',
  missing: 'Новая единица', cert: 'Конфликт сертификатов', archive: 'Изменение в архиве', new: 'Новая карточка',
};
const packs = [
  { value: 'pack10', label: 'Упаковка по 10 штук', description: 'ЕИ-021' },
  { value: 'pack50', label: 'Упаковка по 50 штук', description: 'ЕИ-022' },
];

export default function VariantB() {
  const [data, setData] = useState(restore);
  const [topic, setTopic] = useState<Topic>('inventory');
  const [view, setView] = useState<'loading' | 'ready' | 'error' | 'empty'>('loading');
  const [review, setReview] = useState(false);
  const [notice, setNotice] = useState('');
  const [showSources, setShowSources] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => {
    timer.current = window.setTimeout(() => setView('ready'), 550);
    return () => window.clearTimeout(timer.current);
  }, []);
  function save(changes: Partial<Snapshot>, message: string) {
    const next = { ...data, ...changes };
    setData(next);
    try { sessionStorage.setItem(storageKey, JSON.stringify(next)); setNotice(message); }
    catch { setNotice(message + ' Сохранение после перезагрузки недоступно.'); }
    setReview(false);
  }
  function check(after?: () => void) {
    window.clearTimeout(timer.current);
    setView('loading');
    timer.current = window.setTimeout(() => { setView('ready'); after?.(); }, 650);
  }
  function open(key: Topic) {
    setTopic(key);
    setReview(false);
    requestAnimationFrame(() => heading.current?.focus());
  }
  function verifyFamily(onUnchanged: () => void) {
    check(() => {
      if (data.sourceChanged && !data.revised) {
        save({ revised: true }, 'М-103 изменена в архиве, К-207 добавлена в подтип. Решения по остальным карточкам сохранены.');
        open('archive');
      } else {
        onUnchanged();
      }
    });
  }
  function refreshFamily() {
    verifyFamily(() => setNotice('Состав семейства сверен, решения восстановлены.'));
  }
  const count = data.revised ? 7 : 6;
  const groups: Topic[] = ['batch', 'choice', 'missing', 'cert', ...(data.revised ? ['archive', 'new'] as const : [])];
  const pending = groups.filter(key => !data[key as Exclude<Topic, 'inventory'>]).length;
  const desc: Record<Topic, string> = {
    inventory: `3 типа · ${count} карточек`, batch: `«шт.» и «шт» · ${data.revised ? 2 : 3} карточки`,
    choice: '«уп.» · 2 карточки', missing: '«компл.» · 1 карточка', cert: '2 связи · одна стройка',
    archive: '«шт.» → «уп.» · М-103', new: '«м» · К-207',
  };
  const unitRows = data.revised ? 'М-101, М-102' : 'М-101, М-102, М-103 (архив)';
  return <section className="space-y-4 text-on-surface" aria-label="Рабочее место сверки">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div><h2 className="text-headline-small">Сверка семейства</h2>
        <p className="text-body-medium text-on-surface-variant">Номенклатура · переход на единицы справочника</p></div>
      {view === 'ready' && !data.complete && <Button variant="outlined" onClick={refreshFamily}>Повторить проверку</Button>}
    </div>
    <div role="status" className="text-body-medium text-on-surface-variant">{view === 'ready' && notice}</div>
    {view === 'loading' && <Card><div role="status" className="flex items-center gap-3"><CircularProgress />Сверяем типы, архив и связи сертификатов…</div></Card>}
    {view === 'error' && <Card invalid title="Проверка прервана"><p role="alert">Истекло время чтения архивных карточек. Состав семейства не подтверждён.</p>
      <Button variant="tonal" onClick={refreshFamily}>Повторить чтение</Button></Card>}
    {view === 'empty' && <Card title="Карточек для перехода нет"><p>В этом примере семейство пусто, включая архив и подтипы.</p>
      <Button variant="tonal" onClick={() => check()}>Вернуться к семейству</Button></Card>}
    {view === 'ready' && data.complete && <Card title="Переход завершён"><p>Все {count} карточек используют ссылки на единицы. Обе связи сертификатов сохранены.</p>
      <p>Журнал перехода · Номенклатура · 3 типа проверены и применены вместе.</p></Card>}
    {view === 'ready' && !data.complete && <div className="grid items-start gap-4 md:grid-cols-[minmax(14rem,2fr)_minmax(0,3fr)]">
      <Card flush title="Очередь сверки"><nav aria-label="Разделы сверки" className={LIST_CONTAINER}>
        {(['inventory', ...groups] as Topic[]).map(key => <ListItem key={key} headline={topics[key]} selected={topic === key}
          supporting={key !== 'inventory' && data[key] ? 'Решение сохранено' : desc[key]} onClick={() => open(key)} />)}
      </nav></Card>
      <div className="min-w-0 space-y-3">
        <Card><h3 ref={heading} tabIndex={-1} className="text-title-large">{topics[topic]}</h3>
          {topic === 'inventory' && <>
            <p>Предварительная проверка охватывает действующие и архивные карточки. До подтверждения действует прежняя схема.</p>
            <dl className="grid grid-cols-[1fr_auto] gap-x-3 gap-y-2 text-body-medium">
              <dt>Номенклатура</dt><dd>3 карточки</dd><dt>Крепёж</dt><dd>{data.revised ? '3 карточки' : '2 карточки'}</dd>
              <dt>Комплекты</dt><dd>1 карточка</dd><dt>В том числе в архиве</dt><dd>1 карточка</dd>
            </dl>
            <p>У типа «Крепёж» сохраняется локальное поле «Покрытие». Единица участвует в ключе подбора сертификата.</p>
            {!data.cert && <Button variant="tonal" onClick={() => open('cert')}>Разобрать конфликт сертификатов</Button>}
          </>}
          {topic === 'batch' && <><p>«шт.» и «шт» → Штука · ЕИ-001</p><p>{unitRows}</p>
            <Button variant="tonal" disabled={data.batch} onClick={() => save({ batch: true }, 'Однозначные замены подтверждены.')}>
              {data.batch ? 'Замены подтверждены' : `Подтвердить ${data.revised ? 2 : 3} замены`}</Button></>}
          {(topic === 'choice' || topic === 'archive') && <><p>{topic === 'choice' ? 'Крепёж · К-201, К-202 · исходная единица «уп.»' : 'Архивная М-103 изменилась после первой сверки. Новое значение «уп.» требует отдельного решения.'}</p>
            <RadioGroup label="Связать с записью справочника" items={packs} value={data[topic] || undefined}
              onChange={value => save({ [topic]: value }, 'Выбор единицы сохранён.')} /></>}
          {topic === 'missing' && <><p>Комплекты · Н-301 · «компл.»</p><p>В справочнике нет совпадения. При переходе будет создана единица «Комплект».</p>
            <Button variant="tonal" disabled={data.missing} onClick={() => save({ missing: true }, 'Создание единицы согласовано.')}>{data.missing ? 'Создание согласовано' : 'Согласовать создание'}</Button></>}
          {topic === 'new' && <><p>В подтип «Крепёж» добавлена К-207. Единица «м» соответствует записи «Метр» · ЕИ-002.</p>
            <Button variant="tonal" disabled={data.new} onClick={() => save({ new: true }, 'Новая карточка сверена.')}>Подтвердить замену на метр</Button></>}
          {topic === 'cert' && <>
            <p>Стройка «Северная» · М-101 и М-102</p>
            <p>{data.cert
              ? 'После уточнения марки ключи материалов различаются. Для каждого материала подбирается прежний сертификат.'
              : 'После замены «шт.» и «шт» на ЕИ-001 у двух материалов «Зажим» совпадёт ключ. В этой области для них подобраны разные сертификаты.'}</p>
            <p className="text-on-surface">М-101 → СТ-041<br />М-102 → СТ-072</p>
            {!data.cert && <>
              <Button variant="outlined" onClick={() => setShowSources(!showSources)}>{showSources ? 'Скрыть исходные карточки' : 'Сверить исходные карточки'}</Button>
              {showSources && <><p>По карточкам поставки различаются исполнения зажима. В идентифицирующем поле «Марка» у М-102 пропущен индекс Б.</p>
                <Button variant="tonal" disabled={data.sourceFixed} onClick={() => save({ sourceFixed: true }, 'В примере исправлена марка М-102. Требуется повторная проверка подбора.')}>
                  {data.sourceFixed ? 'Марка уточнена' : 'Уточнить марку М-102'}</Button></>}
              <Button variant="tonal" onClick={() => check(() => data.sourceFixed
                ? save({ cert: true }, 'Повторный подбор подтвердил обе прежние связи.')
                : setNotice('Конфликт сохраняется. Сверьте исходные карточки.'))}>Проверить подбор</Button>
            </>}
          </>}
        </Card>
        <Card title="Переход всего семейства"><p>{pending ? `Осталось разобрать групп: ${pending}.` : `Все решения готовы. Будут повторно проверены все ${count} карточек.`}</p>
          {review ? <><p>Повторная сверка завершена. Схема, значения и связи сертификатов готовы к одновременному применению.</p>
            <Button variant="filled" onClick={() => verifyFamily(() => save({ complete: true }, 'Переход семейства записан в журнал.'))}>Подтвердить переход</Button></>
            : <Button variant="filled" disabled={pending > 0} onClick={() => verifyFamily(() => setReview(true))}>Сверить всё семейство</Button>}
        </Card>
      </div>
    </div>}
    <details className="text-body-small text-on-surface-variant"><summary className="cursor-pointer">Состояния макета</summary>
      <div className="flex flex-wrap gap-2 py-2">
        <Button onClick={() => check()}>Загрузка</Button>
        <Button onClick={() => { window.clearTimeout(timer.current); setView('error'); setReview(false); }}>Ошибка чтения</Button>
        <Button onClick={() => { window.clearTimeout(timer.current); setView('empty'); setReview(false); }}>Пустое семейство</Button>
        <Button disabled={data.sourceChanged || data.complete || view !== 'ready'} onClick={() =>
          save({ sourceChanged: true }, 'В учебном источнике изменены карточки. Изменения обнаружит сверка всего семейства.')}>Изменение и добавление</Button>
        <Button onClick={() => { setTopic('inventory'); setShowSources(false); save(initial, 'Открыт исходный пример.'); check(); }}>Начать заново</Button>
      </div>
    </details>
  </section>;
}
