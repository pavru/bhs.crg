import { useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Button } from '@/shared/ui/Button';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { ThemeToggle } from '@/shared/ui/ThemeToggle';
import { StoryProviders } from '../story-providers';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';

const variants = [
  { value: 'a', label: 'А · Очередь' },
  { value: 'b', label: 'Б · По шагам' },
  { value: 'c', label: 'В · В черновике' },
];

const scenarios = [
  { value: 'mapping', label: 'Свободный ввод на известной стройке', message: '' },
  { value: 'missing', label: 'Материала нет в кэше', message: '' },
  { value: 'offline', label: 'Нет сети', message: 'Нет связи. Отчёт сохранён и уйдёт сам' },
  { value: 'office', label: 'Сервер в офисной сети', message: 'Сервер компании недоступен. Подключитесь к офисной сети.' },
  { value: 'certificate', label: 'Ключ сервера', message: 'Сервер не подтвердил себя. Обратитесь к администратору' },
  { value: 'revoked', label: 'Отозванное устройство', message: 'Доступ отозван' },
  { value: 'old', label: 'Устаревшее приложение', message: 'Обновите приложение, чтобы отправить 1 отчёт' },
  { value: 'closed', label: 'Закрытый период', message: 'Период по 30.09 закрыт. Отчёт сохранён у вас — сообщите менеджеру' },
  { value: 'manager', label: 'Отчёт менеджера', message: 'За 17.09 (день) уже есть отчёт, введённый менеджером.' },
];

function Preview({ page }: { page: string | null }) {
  const [variant, chooseVariant] = useState(variants.find(item => item.value === page)?.value ?? 'a');
  const [scenario, chooseScenario] = useState(scenarios[0].value);
  return <main className="mx-auto grid max-w-3xl gap-5 p-4 sm:p-8">
    <header className="flex items-center justify-between gap-3">
      <h1 className="text-headline-small">Связь и отправка отчётов</h1>
      <ThemeToggle label="Цветовая тема" />
    </header>
    <SegmentedButton items={variants} value={variant} onChange={chooseVariant} aria-label="Вариант" />
    <Select label="Сценарий" value={scenario} onValueChange={chooseScenario}>
      {scenarios.map(item => <SelectItem key={item.value} value={item.value}>{item.label}</SelectItem>)}
    </Select>
    <ReportFlow key={variant + scenario} variant={variant} scenario={scenario} />
  </main>;
}

function ReportFlow({ variant, scenario }: { variant: string; scenario: string }) {
  const mapping = scenario === 'mapping' || scenario === 'missing';
  const [screen, open] = useState(variant === 'c' && mapping ? 'draft' : 'sync');
  const [work, chooseWork] = useState('');
  const [material, chooseMaterial] = useState('');
  const [hasMaterial, refreshMaterial] = useState(scenario !== 'missing');
  const [delivered, deliver] = useState(false);
  const [checked, checkNow] = useState(false);
  const [reminder, toggleReminder] = useState(false);
  const message = scenarios.find(item => item.value === scenario)?.message;
  const showWork = variant !== 'b' || screen === 'work';
  const showMaterial = variant !== 'b' || screen === 'material';
  const canSubmit = work !== '' && material !== '';

  return <section className="mx-auto grid w-full max-w-md gap-4 rounded-xl border border-outline-variant bg-surface p-5">
    <div className="flex items-center justify-between">
      <strong className="text-title-medium">Монтаж‑Восток</strong>
      <Button variant="text" onClick={() => open(screen === 'sync' ? 'draft' : 'sync')}>
        {screen === 'sync' ? 'Мои отчёты' : 'Связь'}
      </Button>
    </div>
    {screen === 'sync' ? <>
      <h2 className="text-headline-small">Связь</h2>
      <div className="grid grid-cols-2 gap-3 rounded-lg bg-surface-container p-4">
        <p>Отчёты<br /><strong>{delivered ? '0' : '1'}</strong></p>
        <p>Фото<br /><strong>{delivered ? '2' : '0'}</strong></p>
        <p className="col-span-2 text-body-medium text-on-surface-variant">
          {checked ? 'Проверено в 18:43' : 'Проверено в 18:40'}
        </p>
      </div>
      {message && !delivered && <p role="status" className="rounded-lg bg-error-container p-3 text-on-error-container">{message}</p>}
      <Button variant="outlined" onClick={() => { checkNow(true); refreshMaterial(true); }} disabled={scenario === 'certificate'}>
        Синхронизировать
      </Button>
      {mapping && !delivered && <Button onClick={() => open(variant === 'b' ? (work ? 'material' : 'work') : 'draft')}>
        {variant === 'a' ? 'Сопоставить работу и материал' : variant === 'b' ? 'Проверить перед отправкой' : 'Вернуться в черновик'}
      </Button>}
      {scenario === 'manager' && !delivered && <div className="flex flex-wrap gap-2">
        <Button variant="outlined" onClick={() => open('manager')}>Открыть его</Button>
        <Button onClick={() => open('confirm')}>Отправить как правку</Button>
      </div>}
      <Button variant="text" onClick={() => toggleReminder(!reminder)}>
        {reminder ? 'Отключить напоминание · 19:00' : 'Напоминать в 19:00'}
      </Button>
    </> : <>
      <h2 className="text-headline-small">{screen === 'manager' ? 'Отчёт менеджера' : '17 сентября · День'}</h2>
      <p className="text-on-surface-variant">Стройка «Северная»</p>
      {(screen === 'manager' || screen === 'confirm') && <div className="grid gap-3 rounded-lg bg-surface-container p-4">
        <p>{screen === 'manager' ? 'Прокладка кабеля · 24 м' : 'Отправить ваш черновик как правку отчёта менеджера?'}</p>
        <Button onClick={() => {
          if (screen === 'confirm') deliver(true);
          open(screen === 'manager' ? 'confirm' : 'sync');
        }}>Отправить как правку</Button>
        <Button variant="text" onClick={() => open('sync')}>Назад</Button>
      </div>}
      {mapping && <div className="grid gap-4 rounded-lg bg-surface-container p-4">
        {showWork && <div className="grid gap-2">
          <p>Введено: «Протянуть питание в секцию Б»</p>
          {delivered ? <strong>Прокладка кабеля</strong> :
            <Select label="Вид работы" value={work} onValueChange={chooseWork} placeholder="Выберите из справочника">
              <SelectItem value="cable">Прокладка кабеля</SelectItem>
              <SelectItem value="tray">Монтаж лотка</SelectItem>
            </Select>}
        </div>}
        {showMaterial && <div className="grid gap-2">
          <p>Введено: «Синий кабель 3×2,5»</p>
          {delivered ? <strong>Кабель ВВГнг 3×2,5</strong> : hasMaterial ?
            <Select label="Номенклатура" value={material} onValueChange={chooseMaterial} placeholder="Выберите из справочника">
              <SelectItem value="vvg">Кабель ВВГнг 3×2,5</SelectItem>
              <SelectItem value="ny">Кабель NYM 3×2,5</SelectItem>
            </Select> : <>
              <p role="status">Нужного материала пока нет в справочнике на телефоне. Черновик сохранён.</p>
              <Button variant="outlined" onClick={() => { refreshMaterial(true); checkNow(true); }}>
                Обновить справочники
              </Button>
            </>}
        </div>}
        {delivered ? <p role="status">Отчёт доставлен. Фото ожидают отправки.</p> : <>
          {screen === 'work' ?
            <Button disabled={!work} onClick={() => open('material')}>Далее · Материал</Button> :
            <Button disabled={!canSubmit} onClick={() => { deliver(true); checkNow(true); }}>Отправить отчёт</Button>}
          {screen === 'material' && <Button variant="text" onClick={() => open('work')}>Назад к работе</Button>}
          <Button variant="text" onClick={() => open('sync')}>Продолжить позже</Button>
        </>}
      </div>}
      {!mapping && screen === 'draft' && <p role="status">Черновик сохранён на телефоне.</p>}
    </>}
  </section>;
}

const params = new URLSearchParams(location.search);
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="MOB-08"><Preview page={params.get('page')} /></StoryProviders>,
);
