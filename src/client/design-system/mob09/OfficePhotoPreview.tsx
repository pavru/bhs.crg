import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { PageHeader } from '@/shared/ui/PageHeader';
import { PhotoGallery } from '@/shared/ui/PhotoGallery';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import shot from '../work21/cable-tray.webp';

const variants = [
  { value: 'office-a', label: 'А · Превью в строке' },
  { value: 'office-b', label: 'Б · Кнопка в строке' },
  { value: 'office-c', label: 'В · Раздел фото' },
];
const lines = [
  { name: 'Прокладка кабеля', volume: '24 м', photos: ['Кабельная трасса', 'Поворот трассы'] },
  { name: 'Монтаж лотка', volume: '12 м', photos: ['Лоток у входа'] },
];

export function OfficePhotoPreview({ page }: { page: string }) {
  const [variant, choose] = useState(page);
  const [scenario, setScenario] = useState('mixed');
  const [showPhotos, setShowPhotos] = useState(false);
  const [gallery, setGallery] = useState<{ title: string; photos: string[]; index: number } | null>(null);
  const [retried, setRetried] = useState(false);
  const stored = scenario === 'pending' ? [] : lines.flatMap(line => line.photos);
  const unavailable = scenario === 'failed' && !retried;
  const cardSection = variant === 'office-c';
  const open = (title: string, photos: string[], index = 0) => setGallery({ title, photos, index });

  return <main className="mx-auto grid max-w-4xl gap-5 p-4 sm:p-8">
    <SegmentedButton items={variants} value={variant} onChange={value => { choose(value); setShowPhotos(false); }} aria-label="Вариант" />
    <Select label="Сценарий" value={scenario} onValueChange={value => { setScenario(value); setRetried(false); }}>
      <SelectItem value="mixed">Часть фото доставлена</SelectItem>
      <SelectItem value="pending">Все фото ожидают</SelectItem>
      <SelectItem value="failed">Оригинал временно недоступен</SelectItem>
    </Select>
    <PageHeader title="Объект на Северной" subtitle="Сергей Иванов · 17 сентября · дневная смена" />
    {cardSection && <SegmentedButton aria-label="Раздел карточки" value={showPhotos ? 'photos' : 'report'}
      items={[{ value: 'report', label: 'Отчёт' }, { value: 'photos', label: `Фото · ${stored.length}` }]}
      onChange={value => setShowPhotos(value === 'photos')} />}
    <section className="grid gap-3 rounded-md bg-surface-container-low p-4">
      <h2 className="text-title-medium">{cardSection && showPhotos ? 'Фото отчёта' : 'Подан без стройки · 8 ч'}</h2>
      {lines.map(line => <div key={line.name} className="grid gap-2 border-b border-outline-variant pb-3">
        <p className="text-body-medium">{line.name} · {line.volume}</p>
        <StatusText tone="neutral">Ожидают загрузки · {scenario === 'pending' ? line.photos.length + 1 : 1}</StatusText>
        {stored.length > 0 && (!cardSection || showPhotos) && (variant === 'office-b'
          ? <div><Button variant="outlined" onClick={() => open(`Фото · ${line.name}`, line.photos)}>Открыть фото · {line.photos.length}</Button></div>
          : <div className="flex flex-wrap gap-2">{line.photos.map((photo, index) => <Button key={photo} variant="text"
            aria-label={`Открыть фото: ${photo}`} onClick={() => open(`Фото · ${line.name}`, line.photos, index)}>
            <img src={shot} alt="" className={cardSection ? 'h-24 w-36 rounded-xs object-cover' : 'size-12 rounded-xs object-cover'} />
            {cardSection && photo}
          </Button>)}</div>)}
      </div>)}
    </section>
    {gallery && <PhotoGallery title={gallery.title} count={gallery.photos.length} initialIndex={gallery.index}
      onClose={() => setGallery(null)} renderPhoto={index => unavailable
        ? <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => setRetried(true) }]}>Не удалось открыть фото.</Banner>
        : <img src={shot} alt={gallery.photos[index]} className="mx-auto max-h-[75vh] w-full object-contain" />} />}
  </main>;
}
