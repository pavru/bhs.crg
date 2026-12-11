import { useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Button, LinkButton } from '@/shared/ui/Button';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { Select, SelectItem } from '@/shared/ui/Select';
import { setFormatLocale } from '@/shared/format/format';
import { StoryProviders } from '../story-providers';
import { Manager } from './Manager';
import { Worker } from './Worker';
import { fieldTheme } from './field-theme';
import { initialDemo, loadDemo, replies, roles, variants, type Reply, type Role, type Variant } from './model';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '@fontsource/roboto/700.css';
import '../catalog.css';
import './preview.css';

const params = new URLSearchParams(location.search);
const variant = (Object.keys(variants) as Variant[]).find(id => id === params.get('page')) ?? 'a';
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
const storageKey = 'work63/' + variant;
const views = { manager: 'Выдача · веб', web: 'Монтажник · веб', field: 'Монтажник · Field' };
type View = keyof typeof views;

function Preview() {
  const [view, setView] = useState<View>(params.get('client') === 'field' ? 'field' : params.get('client') === 'web' ? 'web' : 'manager');
  const [demo, update] = useState(() => loadDemo(storageKey));
  const [role, setRole] = useState<Role>('manager');
  const [reply, setReply] = useState<Reply>('offline');
  const [webReply, setWebReply] = useState<Reply>('online');
  const [ordinary, setOrdinary] = useState(false);
  const [reset, setReset] = useState(0);
  const [confirm, setConfirm] = useState(false);
  useEffect(() => { localStorage.setItem(storageKey, JSON.stringify(demo)); }, [demo]);
  const worker = { demo, update, variant, ordinary, themeStyle: fieldTheme(theme) };
  return <main className="w63-preview">
    <header className="w63-top">
      <div>
        <p className="text-label-medium text-primary">BHS.CRG UI · WORK-63</p>
        <h1 className="text-headline-medium">Дополнительные задания на стройке</h1>
      </div>
      <LinkButton variant="outlined" href={'?page=' + variant + '&client=' + view + '&theme=' + (theme === 'light' ? 'dark' : 'light')}>
        {theme === 'light' ? 'Тёмная тема' : 'Светлая тема'}
      </LinkButton>
    </header>
    <div className="w63-layout">
      <aside className="w63-controls w63-stack" aria-label="Управление макетом">
        <nav className="w63-list" aria-label="Варианты">
          {(Object.keys(variants) as Variant[]).map(id => <LinkButton key={id}
            variant={id === variant ? 'tonal' : 'text'} aria-current={id === variant ? 'page' : undefined}
            href={'?page=' + id + '&client=' + view + '&theme=' + theme}>{variants[id].label}</LinkButton>)}
        </nav>
        <p className="w63-muted">{variants[variant].note}</p>
        <div className="w63-list" role="group" aria-label="Кто работает">
          {(Object.keys(views) as View[]).map(id => <Button key={id} variant={id === view ? 'filled' : 'outlined'}
            aria-pressed={id === view} onClick={() => setView(id)}>{views[id]}</Button>)}
        </div>
        {view === 'manager'
          ? <Select label="Полномочия" value={role} onValueChange={value => setRole(value as Role)}>
            {(Object.keys(roles) as Role[]).map(id => <SelectItem key={id} value={id}>{roles[id]}</SelectItem>)}
          </Select>
          : <Select label="Доступ монтажника на ЖК Маяк" value={ordinary ? 'ordinary' : 'extra'}
            onValueChange={value => setOrdinary(value === 'ordinary')}>
            <SelectItem value="extra">Только по заданиям</SelectItem><SelectItem value="ordinary">Есть обычное назначение</SelectItem>
          </Select>}
        {view === 'field' && <Select label="Ответ при синхронизации" value={reply} onValueChange={value => setReply(value as Reply)}>
          {(Object.keys(replies) as Reply[]).map(id => <SelectItem key={id} value={id}>{replies[id]}</SelectItem>)}
        </Select>}
        {view === 'web' && <Select label="Ответ при записи" value={webReply} onValueChange={value => setWebReply(value as Reply)}>
          <SelectItem value="online">Сохранение разрешено</SelectItem><SelectItem value="conflict">Версия отчёта изменилась</SelectItem>
        </Select>}
        <Button variant="text" onClick={() => setConfirm(true)}>Сбросить пример</Button>
        <details className="w63-example">
          <summary>Как проверить отмену</summary>
          <ol>
            <li>Выдайте Ивану кабель на ЖК Маяк. Задание на светильники уже есть.</li>
            <li>В Field включите разрешённую доставку и обновите задания через «Связь». Затем переключитесь на «Без сети» и сохраните факт.</li>
            <li>В вебе отмените задание. В Field попробуйте синхронизацию с закрытым периодом или разрешённую доставку по прежнему подтверждению.</li>
          </ol>
        </details>
      </aside>
      <div className="w63-stage" key={reset}>
        <div hidden={view !== 'manager'}><Manager key={role} demo={demo} update={update} variant={variant} role={role} /></div>
        <div hidden={view !== 'web'}><Worker {...worker} field={false} reply={webReply} /></div>
        <div hidden={view !== 'field'}><Worker {...worker} field reply={reply} /></div>
      </div>
    </div>
    <ConfirmDialog open={confirm} onOpenChange={setConfirm} title="Сбросить пример?"
      confirmLabel="Сбросить" description="Задания, отчёты и очередь этой демонстрации вернутся к исходному состоянию." onConfirm={() => {
        update(initialDemo()); setReset(value => value + 1); setReply('offline'); setWebReply('online'); setOrdinary(false);
      }} />
  </main>;
}

document.documentElement.dataset.theme = theme;
setFormatLocale('ru-RU');
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="WORK-63"><Preview /></StoryProviders>,
);
