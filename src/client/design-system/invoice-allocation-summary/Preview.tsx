import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { Icon } from '@/shared/ui/Icon';
import { Description } from '@/shared/ui/icons';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { InvoicePreview } from './AllocationPreview';
import { scenarios, variants, type ScenarioKey, type Variant } from './scenarios';

type Device = 'laptop' | 'phone';

function remember(key: string, value: string) {
  const next = new URL(location.href);
  next.searchParams.set(key, value);
  history.replaceState(null, '', next);
}

function FilePreview() {
  return <aside className="allocation-file" aria-label="Демонстрационный файл счёта">
    <header className="flex items-center gap-2 px-4 py-3 text-label-large text-on-surface-variant">
      <Icon icon={Description} size={20} aria-hidden />Файл счёта
    </header>
    <div className="allocation-paper">
      <p className="text-title-medium">Счёт на оплату №104</p>
      <p>от 19 ноября 2026 г.</p>
      <dl>
        <dt>Поставщик</dt><dd>Электрокомплект</dd>
        <dt>Плательщик</dt><dd>Монтажстрой</dd>
        <dt>Сумма к оплате</dt><dd>16 129,80 ₽</dd>
      </dl>
    </div>
  </aside>;
}

export function Preview({ params }: { params: URLSearchParams }) {
  const [page, setPage] = useState<Variant | 'all'>(() => variants.find(variant => variant.key === params.get('page'))?.key ?? 'all');
  const [device, setDevice] = useState<Device>(() => {
    const firstDevice = params.get('device');
    return firstDevice === 'phone' || (firstDevice !== 'laptop' && matchMedia('(max-width: 600px)').matches) ? 'phone' : 'laptop';
  });
  const [scenario, setScenario] = useState<ScenarioKey>(() => {
    const selected = Object.keys(scenarios).find(key => key === params.get('scenario')) as ScenarioKey | undefined;
    return selected ?? 'pair';
  });
  const shown = page === 'all' ? variants : variants.filter(variant => variant.key === page);
  return <main className="allocation-demo" data-device={device}>
    <header className="allocation-toolbar">
      <div>
        <h1 className="text-headline-small">Свёрнутая «Разноска»</h1>
        <p className="text-body-medium text-on-surface-variant">
          {device === 'laptop' ? 'Ноутбук · 1366 × 650' : 'Телефон · 390 × 844'}
        </p>
      </div>
      <div className="allocation-controls">
        <SegmentedButton<Device> aria-label="Размер экрана" value={device}
          items={[{ value: 'laptop', label: 'Ноутбук' }, { value: 'phone', label: 'Телефон' }]}
          onChange={next => { setDevice(next); remember('device', next); }} />
        <div className="allocation-scenario">
          <Select label="Сценарий" value={scenario} density="dense" onValueChange={next => {
            setScenario(next as ScenarioKey); remember('scenario', next);
          }}>
            {Object.entries(scenarios).map(([key, value]) => <SelectItem key={key} value={key}>{value.label}</SelectItem>)}
          </Select>
        </div>
      </div>
    </header>
    {page !== 'all' && <div className="allocation-back">
      <Button variant="text" onClick={() => { setPage('all'); remember('page', 'all'); }}>К сравнению вариантов</Button>
    </div>}
    <div className={page === 'all' ? 'allocation-comparison' : 'allocation-full-view'}>
      {shown.map(variant => <section key={`${variant.key}:${scenario}`} className="allocation-variant" aria-label={`${variant.mark} · ${variant.title}`}>
        <header className="allocation-variant-heading">
          <h2 className="text-title-medium">{variant.mark} · {variant.title}</h2>
          {page === 'all' && <Button variant="text" onClick={() => {
            setPage(variant.key); remember('page', variant.key);
          }} aria-label={`Открыть вариант ${variant.mark} в карточке`}>В карточке</Button>}
        </header>
        <InvoicePreview variant={variant.key} scenario={scenario} compact={page === 'all'} />
      </section>)}
      {page !== 'all' && device === 'laptop' && <FilePreview />}
    </div>
  </main>;
}
