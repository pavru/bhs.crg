import { useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Modal, ModalAction, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StoryProviders } from '../story-providers';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';

const variants = [
  { id: 'a', label: 'А · Сравнение в одном окне' },
  { id: 'b', label: 'Б · Привязка по шагам' },
  { id: 'c', label: 'В · Выбор в карточке отчёта' },
];
const scenarios = [
  { id: 'merge', label: 'Объединение, часы расходятся' },
  { id: 'equal', label: 'Объединение, часы совпадают' },
  { id: 'new', label: 'Совпадения нет' },
  { id: 'closed', label: 'Период закрыт' },
  { id: 'draft', label: 'Совпал скрытый черновик' },
  { id: 'accepted', label: 'Совпал принятый отчёт' },
  { id: 'stale', label: 'Предпросмотр устарел' },
  { id: 'read', label: 'Только просмотр' },
];
const sites = [
  { value: 'east', label: 'РП «Восточная»', description: 'Найден ночной отчёт от 16 ноября' },
  { value: 'north', label: 'Склад «Северный»', description: 'Отчёта за эту смену пока нет' },
];
const params = new URLSearchParams(location.search);
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
const source = 'Подстанция на Седанке';
const shift = 'Андрей Ким · 16 ноября 2026 · ночная смена';

function Demo({ variant, scenario }: { variant: string; scenario: string }) {
  const [site, setSite] = useState(scenario === 'new' ? 'north' : 'east');
  const [open, setOpen] = useState(false);
  const [preview, setPreview] = useState(false);
  const [stale, setStale] = useState(false);
  const [refreshed, setRefreshed] = useState(false);
  const [linked, setLinked] = useState(false);
  const [hours, setHours] = useState<'source' | 'target'>();
  const staged = variant === 'b';
  const inline = variant === 'c';
  const target = sites.find(item => item.value === site)!;
  const matching = site === 'east';
  const targetHours = scenario === 'equal' ? 8 : refreshed ? 7 : 6;
  const hidden = matching && scenario === 'draft';
  const different = matching && !hidden && targetHours !== 8;
  const closed = scenario === 'closed';
  const choose = (next: string) => { setSite(next); setStale(false); setRefreshed(false); setHours(undefined); };
  const openDialog = () => { setPreview(inline); setOpen(true); };

  return <section className="space-y-4 rounded-md border border-outline-variant bg-surface p-5">
    {linked ? <Banner tone="success">Отчёт привязан. Стройка — {target.label}.</Banner> : <>
      <div><h2 className="text-title-large">{source}</h2><p className="text-body-medium text-on-surface-variant">{shift}</p></div>
      <p className="text-body-medium">Без стройки · Подан · 8 ч</p>
      <p className="text-body-medium">Монтаж лотка — 12 м · 2 фото · Маркировка линий — 4 шт.</p>
      {scenario !== 'read' && <>
        {inline && <RadioGroup label="Целевая стройка" items={sites} value={site} onChange={choose} />}
        <Button onClick={openDialog}>{inline ? 'Проверить и привязать' : 'Привязать к стройке'}</Button>
      </>}
    </>}
    <Modal open={open} onOpenChange={setOpen} wide={variant === 'a'} title={staged && !preview ? 'Выбрать стройку' : 'Привязать отчёт'}
      footer={<>
        <ModalExit>Отмена</ModalExit>
        {staged && preview && <ModalAction onClick={() => { setPreview(false); setStale(false); }}>Назад</ModalAction>}
        <ModalPrimary disabled={(!staged || preview) && !stale && (closed || hidden || different && !hours)} onClick={() => {
          if (staged && !preview) { setPreview(true); return; }
          if (stale) { setStale(false); setRefreshed(true); setHours(undefined); return; }
          if (scenario === 'stale' && !refreshed) { setStale(true); return; }
          setLinked(true); setOpen(false);
        }}>{stale ? 'Обновить предпросмотр' : staged && !preview ? 'Сверить отчёты' : 'Подтвердить привязку'}</ModalPrimary>
      </>}>
      <div className="space-y-4">
        <p className="text-body-medium">{shift}</p>
        {!inline && (!staged || !preview) && (staged
          ? <RadioGroup label="Целевая стройка" items={sites} value={site} onChange={choose} />
          : <Select label="Целевая стройка" value={site} onValueChange={choose}>
            {sites.map(item => <SelectItem key={item.value} value={item.value}>{item.label}</SelectItem>)}
          </Select>)}
        {(!staged || preview) && <>
          {closed && <Banner tone="error">Период закрыт. Привязка недоступна.</Banner>}
          {hidden && <Banner tone="warning">Совпал черновик. Автоподача 18 ноября в 00:00 по поясу стройки. Привязка станет доступна после подачи.</Banner>}
          {matching && scenario === 'accepted' && <Banner tone="warning">Совпавший отчёт уже принят. После объединения он снова будет ждать приёмки.</Banner>}
          {stale && <Banner tone="error">Отчёт изменился. Обновите предпросмотр перед подтверждением.</Banner>}
          {different && <Banner tone="warning">Неполный: проверьте часы. Оба исходных значения и ваш выбор сохранятся в журнале.</Banner>}
          <div className={variant === 'a' ? 'grid gap-4 sm:grid-cols-2' : 'space-y-4'}>
            <div className="rounded-md bg-surface-container-low p-4">
              <h3 className="text-title-medium">Без стройки · 8 ч</h3>
              <p className="text-body-medium">{source}</p>
              <ul className="mt-2 space-y-1 text-body-medium">
                <li>Монтаж лотка — 12 м · 2 фото</li><li>Маркировка линий — 4 шт.</li>
              </ul>
            </div>
            <div className="rounded-md bg-surface-container-low p-4">
              <h3 className="text-title-medium">{target.label}</h3>
              {hidden ? <p className="text-body-medium">Черновик за ту же смену</p> : matching ? <>
                <p className="text-body-medium">Совпавший отчёт № 184 · {targetHours} ч</p>
                <p className="mt-2 text-body-medium">Прокладка кабеля — 40 м · 1 фото</p>
              </> : <p className="text-body-medium">Будет создан отчёт за эту смену · 8 ч</p>}
            </div>
          </div>
          {different && <RadioGroup label="Часы итогового отчёта" value={hours} onChange={setHours} items={[
            { value: 'source', label: '8 ч из отчёта без стройки' },
            { value: 'target', label: `${targetHours} ч из совпавшего отчёта` },
          ]} />}
        </>}
      </div>
    </Modal>
  </section>;
}

export function Review() {
  const [variant, setVariant] = useState(variants.find(item => item.id === params.get('page'))?.id ?? 'a');
  const [scenario, setScenario] = useState('merge');
  return <main className="mx-auto max-w-5xl space-y-4 p-4 sm:p-6">
    <header><h1 className="text-headline-medium">Отчёты без стройки</h1><p className="text-body-medium text-on-surface-variant">Демонстрационные данные</p></header>
    <nav aria-label="Варианты макета" className="flex flex-wrap gap-2">
      {variants.map(item => <Button key={item.id} variant={item.id === variant ? 'tonal' : 'text'}
        aria-current={item.id === variant ? 'page' : undefined} onClick={() => setVariant(item.id)}>{item.label}</Button>)}
    </nav>
    <Select label="Сценарий" value={scenario} onValueChange={setScenario}>
      {scenarios.map(item => <SelectItem key={item.id} value={item.id}>{item.label}</SelectItem>)}
    </Select>
    <Demo key={`${variant}-${scenario}`} variant={variant} scenario={scenario} />
  </main>;
}

document.documentElement.dataset.theme = theme;
createRoot(document.getElementById('root')!).render(<StoryProviders theme={theme} component="MOB-05"><Review /></StoryProviders>);
