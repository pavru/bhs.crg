import { useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Banner } from '@/shared/ui/Banner';
import { Button, LinkButton } from '@/shared/ui/Button';
import { Select, SelectItem } from '@/shared/ui/Select';
import { setFormatLocale } from '@/shared/format/format';
import { StoryProviders } from '../story-providers';
import { ReportDemo, type Network } from './Report';
import { reportKey, scenarios, variants, type Scenario, type Variant } from './model';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '@fontsource/roboto/700.css';
import '../catalog.css';
import './preview.css';

const links = Object.entries(variants) as [Variant, typeof variants[Variant]][];
const letters = { a: 'А', b: 'Б', c: 'В' };
const params = new URLSearchParams(location.search);
const rawPage = params.get('page');
const variant = links.find(([id]) => id === rawPage)?.[0] ?? 'a';
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
const networkModes = {
  offline: 'Без сети',
  online: 'В сети · доставка пройдёт',
  conflict: 'В сети · другая версия отчёта',
  closed: 'В сети · период закрылся',
} as const;

export function Review() {
  const [field, setField] = useState(params.get('client') === 'field');
  const [scenario, setScenario] = useState<Scenario>('accepted');
  const [network, setNetwork] = useState<Network>('offline');
  const [reset, setReset] = useState(0);
  return <main className="w66-preview">
    <header className="w66-review-head">
      <div>
        <p className="w66-kicker">BHS.CRG UI / WORK-66</p>
        <h1>Исправление сменного отчёта</h1>
      </div>
      <LinkButton href="/?section=mockups&project=work-66-report-editing">В каталог макетов</LinkButton>
    </header>
    <div className="w66-review-layout">
      <aside className="w66-controls w66-stack" aria-label="Управление макетом">
        <nav className="w66-options" aria-label="Варианты">
          {links.map(([id, option]) => <LinkButton key={id}
            className={id === variant ? 'w66-current' : ''}
            variant={id === variant ? 'tonal' : 'text'}
            href={`?page=${id}&client=${field ? 'field' : 'web'}&theme=${theme}`}>
            {letters[id]} · {option.name}
          </LinkButton>)}
        </nav>
        <h2 className="text-title-large">{letters[variant]} · {variants[variant].name}</h2>
        <p className="w66-muted">{variants[variant].idea}</p>
        <div className="w66-actions" role="group" aria-label="Клиент">
          <Button variant={!field ? 'filled' : 'outlined'} aria-pressed={!field} onClick={() => setField(false)}>Веб</Button>
          <Button variant={field ? 'filled' : 'outlined'} aria-pressed={field} onClick={() => setField(true)}>Field</Button>
        </div>
        <Select label="Отчёт для проверки" value={scenario} onValueChange={value => {
          setScenario(value as Scenario); setNetwork('offline');
        }}>
          {Object.entries(scenarios).map(([id, name]) => <SelectItem key={id} value={id}>{name}</SelectItem>)}
        </Select>
        {field && <Select label="Ответ при синхронизации" value={network} onValueChange={value => setNetwork(value as Network)}>
          {Object.entries(networkModes).map(([id, name]) => <SelectItem key={id} value={id}>{name}</SelectItem>)}
        </Select>}
        <Button variant="text" onClick={() => {
          localStorage.removeItem(reportKey(variant, scenario));
          setNetwork('offline');
          setReset(value => value + 1);
        }}>Сбросить пример</Button>
        <Banner tone="info">Данные демонстрационные. {field
          ? 'Сначала сохраните правку без сети. Затем выберите ответ при синхронизации и откройте очередь.'
          : 'Откройте исправление. Попробуйте удалить строку с фото или заменить кабель на светильник.'}</Banner>
      </aside>
      <div className="w66-stage">
        <div hidden={field}><ReportDemo key={`web/${scenario}/${reset}`} variant={variant}
          scenario={scenario} field={false} network="online" /></div>
        <div hidden={!field}><ReportDemo key={`field/${scenario}/${reset}`} variant={variant}
          scenario={scenario} field network={network} /></div>
      </div>
    </div>
  </main>;
}

document.documentElement.dataset.theme = theme;
setFormatLocale('ru-RU');
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="WORK-66"><Review /></StoryProviders>,
);
