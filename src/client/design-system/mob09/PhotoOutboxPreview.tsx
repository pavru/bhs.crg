import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { ThemeToggle } from '@/shared/ui/ThemeToggle';

const variants = [
  { value: 'a', label: 'А · В строке' },
  { value: 'b', label: 'Б · Отдельный шаг' },
  { value: 'c', label: 'В · Экран связи' },
];
const scenarios = [
  { value: 'draft', label: 'Черновик без сети' },
  { value: 'pending', label: 'Отчёт принят, фото ожидает' },
  { value: 'refused', label: 'Фото отклонено сервером' },
];

export function PhotoOutboxPreview({ page }: { page: string | null }) {
  const [variant, chooseVariant] = useState(variants.find(item => item.value === page)?.value ?? 'a');
  const [scenario, chooseScenario] = useState('draft');
  return <main className="mx-auto grid max-w-3xl gap-5 p-4 sm:p-8">
    <header className="flex items-center justify-between gap-3">
      <h1 className="text-headline-small">Фото к отчёту</h1>
      <ThemeToggle label="Цветовая тема" />
    </header>
    <SegmentedButton items={variants} value={variant} onChange={chooseVariant} aria-label="Вариант" />
    <Select label="Сценарий" value={scenario} onValueChange={chooseScenario}>
      {scenarios.map(item => <SelectItem key={item.value} value={item.value}>{item.label}</SelectItem>)}
    </Select>
    <Report key={variant + scenario} variant={variant} scenario={scenario} />
  </main>;
}

function Report({ variant, scenario }: { variant: string; scenario: string }) {
  const [stage, setStage] = useState(scenario === 'draft' ? 'draft' : 'accepted');
  const [photo, setPhoto] = useState(scenario === 'draft' ? 'none' : scenario);
  const [screen, setScreen] = useState(scenario !== 'draft' && variant === 'c' ? 'connection' : 'report');
  const [source, setSource] = useState(false);
  const [view, setView] = useState(false);
  const editing = stage === 'draft';
  const connection = screen === 'connection';
  const showPhotos = editing ? variant !== 'b' || screen === 'photos' : variant !== 'c' || connection;
  const state = photo === 'stored' ? 'Доставлено' : photo === 'refused' ? 'Файл сохранён на устройстве' :
    editing ? 'Сохранено на устройстве' : 'Ожидает отправки';

  return <section className="mx-auto grid w-full max-w-md gap-4 rounded-xl border border-outline-variant bg-surface p-5">
    <div className="flex items-center justify-between gap-3">
      <h2 className="text-title-large">{connection ? 'Связь' : screen === 'photos' ? 'Фото строки' : '17 сентября · День'}</h2>
      {!editing && variant === 'c' && <Button variant="text" onClick={() => setScreen(connection ? 'report' : 'connection')}>
        {connection ? 'К отчёту' : 'Связь'}
      </Button>}
    </div>
    <div className="grid gap-1 border-b border-outline-variant pb-3">
      <p className="text-label-large" role="status">{editing ? 'Черновик · нет связи' : 'Отчёт принят'}</p>
      <p>Прокладка кабеля · 24 м</p>
    </div>
    {editing && !showPhotos && <Button variant="outlined" onClick={() => setScreen('photos')}>
      Фото к строке{photo !== 'none' && ' · 1'}
    </Button>}
    {!editing && !showPhotos && <Button variant="outlined" onClick={() => setScreen('connection')}>
      Доставка фото · {photo === 'pending' ? '1 ожидает' : photo === 'refused' ? '1 требует внимания' : '0 ожидает'}
    </Button>}
    {showPhotos && <div className="grid gap-3 rounded-lg bg-surface-container p-3">
      <h3 className="text-title-medium">{connection ? 'Доставка файлов' : 'Снимки строки'}</h3>
      {!editing && photo === 'none' && <p className="text-body-medium">В строке нет снимков</p>}
      {editing && <p className="text-body-medium text-on-surface-variant">Если в снимке есть координаты, они сохранятся в отчёте как данные о месте съёмки.</p>}
      {photo !== 'none' && <>
        <p className="text-body-medium">Кабельная трасса.jpg · {state}</p>
        {photo === 'refused' && <p className="text-on-error-container">Фото превышает предел размера из настроек компании.</p>}
        <div className="flex flex-wrap gap-2">
          {photo !== 'stored' && <Button variant="outlined" onClick={() => setView(value => !value)}>{view ? 'Закрыть снимок' : 'Открыть снимок'}</Button>}
          {editing && <Button variant="text" onClick={() => { setPhoto('none'); setView(false); }}>Удалить из строки</Button>}
          {photo === 'pending' && <Button onClick={() => setPhoto('stored')}>Синхронизировать</Button>}
        </div>
        {view && <div className="grid gap-1 rounded-md border border-outline-variant p-3" role="status">
          <p>Кабельная трасса.jpg</p><p className="text-body-medium">Локальный файл · координаты сохранены</p>
        </div>}
      </>}
      {editing && photo === 'none' && (source ? <div className="flex flex-wrap gap-2">
        {['Сделать снимок', 'Выбрать снимок'].map(action => <Button key={action} onClick={() => {
          setPhoto('local'); setSource(false);
        }}>{action}</Button>)}
      </div> : <Button variant="outlined" onClick={() => setSource(true)}>Добавить фото</Button>)}
    </div>}
    {editing && screen === 'photos' ? <Button onClick={() => setScreen('report')}>Готово</Button> : editing &&
      <Button onClick={() => {
        setStage('accepted');
        setPhoto(photo === 'none' ? 'none' : 'pending');
        setView(false);
      }}>Подать отчёт</Button>}
  </section>;
}
