import { useEffect, useRef, useState, type ReactNode } from 'react';
import { Icon } from '@/shared/ui/Icon';
import { ListDetailShell } from '@/shared/ui/ListDetailShell';
import { useListDetailView } from '@/shared/ui/listDetailView';
import { ArrowBack, ChevronRight, LinkIcon, Refresh } from '@/shared/ui/icons';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Modal } from '@/shared/ui/Modal';
import { PageHeader } from '@/shared/ui/PageHeader';
import { Select, SelectItem } from '@/shared/ui/Select';
import { SideSheet } from '@/shared/ui/SideSheet';
import { TextField } from '@/shared/ui/TextField';
import { dtCard, dtDensity, dtTable, dtTd, dtTh } from '@/shared/ui/dataTable';
import { OnecBranchFilter } from '@/features/common-data/onec/OnecBranchFilter';
import { PositionDetail } from './PositionDetail';
import { branches, describe, initialLinks, positions, type Links, type Position } from './sample';

const variants = [
  ['a', 'А · Окно из номенклатуры'],
  ['b', 'Б · Список и детали'],
  ['c', 'В · Таблица и боковой лист'],
] as const;
const scenarios = [
  ['ready', 'Полный снимок'],
  ['failed', 'Обновление завершилось ошибкой'],
  ['offline', 'Подключение выключено'],
  ['none', 'Ещё нет снимка'],
  ['empty', 'Пустой полный снимок'],
  ['running', 'Обновление выполняется'],
  ['conflict', 'Конкурентное изменение'],
] as const;
const roles = [
  ['operator', 'Оператор'],
  ['reader', 'Только внешний снимок'],
  ['noCatalog', 'Снятие без чтения карточек'],
] as const;
const filters = [
  ['all', 'Все позиции'],
  ['unlinked', 'Без связи'],
  ['review', 'К разбору'],
  ['missing', 'Пропали из снимка'],
] as const;

type Options = ReadonlyArray<readonly [string, string]>;
type Saved = { links: Links; attempt: 'failed' | 'completed' | 'running'; published: boolean };
const card = 'min-w-0 rounded-md border border-outline-variant bg-surface';
const muted = 'text-body-medium text-on-surface-variant';

function Choice({ label, value, options, onChange }: { label: string; value: string; options: Options; onChange: (value: string) => void }) {
  return <Select label={label} density="dense" value={value} onValueChange={onChange}>
    {options.map(([key, text]) => <SelectItem key={key} value={key}>{text}</SelectItem>)}
  </Select>;
}

export function Review({ params }: { params: URLSearchParams }) {
  const [variant, setVariant] = useState<string>(variants.find(([key]) => key === params.get('page'))?.[0] ?? 'b');
  const [scenario, setScenario] = useState<string>(scenarios.find(([key]) => key === params.get('scenario'))?.[0] ?? 'ready');
  const [role, setRole] = useState<string>(roles.find(([key]) => key === params.get('role'))?.[0] ?? 'operator');
  useEffect(() => {
    const url = new URL(location.href);
    url.searchParams.set('page', variant);
    url.searchParams.set('scenario', scenario);
    url.searchParams.set('role', role);
    history.replaceState(history.state, '', url);
  }, [variant, scenario, role]);
  const [reset, setReset] = useState(0);
  const key = 'onec04-sample-' + variant + '-' + scenario;

  const toolbar = <aside aria-label="Настройки макета" className="grid gap-3 border-b border-outline-variant bg-surface-container-low px-4 py-3 sm:grid-cols-[1fr_1fr_1fr_auto]">
    <Choice label="Макет" value={variant} options={variants} onChange={setVariant} />
    <Choice label="Сценарий макета" value={scenario} options={scenarios} onChange={setScenario} />
    <Choice label="Права в макете" value={role} options={roles} onChange={setRole} />
    <Button variant="text" onClick={() => { sessionStorage.removeItem(key); setReset(reset + 1); }}>Сбросить макет</Button>
  </aside>;

  return <Desk key={key + '-' + role + '-' + reset} cacheKey={key} variant={variant} scenario={scenario} role={role} toolbar={toolbar} />;
}

function Desk({ cacheKey, variant, scenario, role, toolbar }: {
  cacheKey: string; variant: string; scenario: string; role: string; toolbar: ReactNode;
}) {
  const [saved, setSaved] = useState<Saved>(() => {
    const cached = sessionStorage.getItem(cacheKey);
    return cached ? JSON.parse(cached) : {
      links: scenario === 'none' || scenario === 'empty' ? {} : initialLinks,
      attempt: scenario === 'failed' ? 'failed' : scenario === 'running' ? 'running' : 'completed',
      published: false,
    };
  });
  const [opened, setOpened] = useState(true);
  const [branch, setBranch] = useState('all');
  const [filter, setFilter] = useState('all');
  const [query, setQuery] = useState('');
  const [selected, setSelected] = useState<string>();
  const layout = useListDetailView();
  const [conflict, setConflict] = useState(scenario === 'conflict');
  const [notice, setNotice] = useState('');
  const detailAnchor = useRef<HTMLDivElement>(null);
  const catalog = role === 'operator';
  const canMatch = role !== 'reader';
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined);
  useEffect(() => () => clearTimeout(timer.current), []);
  useEffect(() => { sessionStorage.setItem(cacheKey, JSON.stringify(saved)); }, [cacheKey, saved]);

  const hasSnapshot = scenario !== 'none' || saved.published;
  const rows = hasSnapshot && scenario !== 'empty' ? positions : [];
  const visible = rows.filter(pos => {
    if ((pos.state === 'missing') !== (filter === 'missing')) return false;
    if (pos.state === 'missing' && !saved.links[pos.code]) return false;
    if (filter !== 'missing' && branch !== 'all' && pos.path !== branch && !pos.path?.startsWith(branch + ' / ')) return false;
    const link = saved.links[pos.code];
    if (filter === 'unlinked' && (link || pos.state)) return false;
    if (filter === 'review' && describe(pos, link, catalog).status !== 'Требует разбора') return false;
    return (pos.name + ' ' + pos.code).toLocaleLowerCase('ru').includes(query.trim().toLocaleLowerCase('ru'));
  });
  const current = rows.find(item => item.code === selected);

  function refresh() {
    setNotice('');
    setSaved(state => ({ ...state, attempt: 'running' }));
    timer.current = setTimeout(() => {
      setSaved(state => scenario === 'failed'
        ? { ...state, attempt: 'failed' } : { ...state, attempt: 'completed', published: true });
    }, 850);
  }

  function show(code: string) {
    setSelected(code);
    layout.showDetail();
    requestAnimationFrame(() => detailAnchor.current?.focus());
  }

  function clearSelection() {
    setSelected(undefined);
    layout.showList();
  }

  function backToList() {
    const code = selected;
    clearSelection();
    requestAnimationFrame(() => { if (code) document.getElementById(code)?.focus(); });
  }

  function save(code: string, id?: string) {
    if (conflict) return false;
    const links = { ...saved.links };
    if (id) links[code] = id;
    else delete links[code];
    setSaved({ ...saved, links });
    setNotice(id ? 'Связь сохранена.' : 'Связь снята.');
    return true;
  }

  const details = current && <div ref={detailAnchor} tabIndex={-1} className="focus:outline-none">
    <PositionDetail key={current.code} position={current} targetId={saved.links[current.code]}
      catalog={catalog} canMatch={canMatch} conflict={conflict} save={id => save(current.code, id)}
      reread={() => {
        setSaved(state => ({ ...state, links: { ...state.links, [current.code]: state.links[current.code] === '1294' ? '1062' : '1294' } }));
        setConflict(false);
      }} />
  </div>;

  const sourceStatus = <section className="space-y-3" aria-label="Состояние обмена">
    <div className={card + ' flex flex-wrap items-center justify-between gap-3 p-4'}>
      <div className="flex flex-wrap items-center gap-x-5 gap-y-1">
        <div className="text-title-medium">УНФ</div>
        <div className={muted}>{hasSnapshot ? 'Полный снимок · 07.12.2026, ' + (saved.published ? '10:14' : '09:20') : 'Полного снимка ещё нет'}</div>
        {hasSnapshot && saved.attempt === 'completed' && <div className={muted}>Последняя попытка · успешно</div>}
      </div>
      {role === 'operator' && <Button variant="tonal" icon={<Icon icon={Refresh} size={18} />} onClick={refresh}
        disabled={scenario === 'offline' || saved.attempt === 'running'}>Обновить снимок</Button>}
    </div>
    {saved.attempt === 'failed' && <Banner tone="error">Обновление в 10:12 завершилось ошибкой. Доступен полный снимок от 09:20.</Banner>}
    {saved.attempt === 'running' && <Banner tone="info">Получаем данные из УНФ. Опубликованный снимок доступен.</Banner>}
    {scenario === 'offline' && <Banner tone="info">Подключение выключено. Можно работать с сохранённым снимком.</Banner>}
    {notice && <Banner tone="success">{notice}</Banner>}
  </section>;

  const filtered = <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-[minmax(12rem,1fr)_auto_auto]">
    <TextField label="Поиск по названию или коду 1С" placeholder="Поиск по названию или коду 1С" density="dense" value={query} onChange={event => {
      setQuery(event.target.value);
      clearSelection();
    }} />
    <Choice label="Показать" value={filter} options={filters} onChange={value => {
      setFilter(value);
      clearSelection();
    }} />
    {variant !== 'b' && filter !== 'missing' && <Choice label="Ветка 1С" value={branch}
      options={[['all', 'Все ветки'], ...branches.map(path => [path, path] as const)]} onChange={value => {
        setBranch(value);
        clearSelection();
      }} />}
  </div>;

  const branchFilter = variant === 'b' && filter !== 'missing' && <OnecBranchFilter
    branches={branches.map(path => {
      const segments = path.split(' / ');
      return { id: path, name: segments.at(-1) ?? path, path, depth: segments.length - 1 };
    })}
    branch={branch === 'all' ? '' : branch} onPick={value => {
      setBranch(value || 'all');
      clearSelection();
    }} />;

  const blank = <p className={muted + ' p-5'}>{!hasSnapshot ? 'Запустите обмен, чтобы получить первый полный снимок.'
    : !rows.length ? 'Полный снимок опубликован и не содержит позиций.'
      : 'Позиции по заданным условиям не найдены.'}</p>;
  const list = visible.length ? <ul className="divide-y divide-outline-variant">
    {visible.map(pos => <PositionRow key={pos.code} position={pos} link={saved.links[pos.code]} catalog={catalog}
      active={current?.code === pos.code} show={() => show(pos.code)} />)}
  </ul> : blank;

  if (variant === 'a') return <>
    <div className="mx-auto max-w-7xl p-6">
      <PageHeader title="Номенклатура" subtitle="Общие данные / Системная номенклатура"
        actions={<Button variant="tonal" icon={<Icon icon={LinkIcon} size={18} />} onClick={() => setOpened(true)}>Сопоставление с 1С</Button>} />
    </div>
    <Modal open={opened} onOpenChange={setOpened} title="Сопоставление с 1С" wide nothingToLose>
      <div className="space-y-4">
        {toolbar}
        {sourceStatus}
        {current ? <>
          <Button icon={<Icon icon={ArrowBack} size={18} />} onClick={backToList}>К списку</Button>
          {details}
        </> : <>{filtered}<div className={card}>{list}</div></>}
      </div>
    </Modal>
    {!opened && toolbar}
  </>;

  return <>
    {toolbar}
    <main className="mx-auto max-w-7xl space-y-4 px-4 py-6 lg:px-7">
      <PageHeader title="Сопоставление с 1С" subtitle="Общие данные / Системная номенклатура" icon={<Icon icon={LinkIcon} size={18} />} />
      {sourceStatus}
      {filtered}
      {branchFilter}
      {variant === 'b' ? <ListDetailShell title="Позиции УНФ" view={{ ...layout, showList: backToList }} embedded
        nav={<div className={card}><h2 className="border-b border-outline-variant px-4 py-3 text-title-small">
          {filter === 'missing' ? 'Сохранённые связи отсутствующих позиций' : 'Позиции УНФ'} · {visible.length}
        </h2>{list}</div>}
        detail={<div className="w-full @2xl/ld:pl-4"><div className={card + ' p-4'}>
          {details ?? <p className={muted}>Выберите позицию, чтобы увидеть путь и связь.</p>}
        </div></div>} /> : <>
        {visible.length ? <div className={dtCard + ' ' + dtDensity}>
          <table className={dtTable}>
            <thead><tr>{['Позиция УНФ', 'Карточка BHS.CRG', 'Состояние', 'Действие'].map(col =>
              <th className={dtTh} scope="col" key={col}>{col}</th>)}</tr></thead>
            <tbody>{visible.map(pos => {
              const link = saved.links[pos.code];
              const info = describe(pos, link, catalog);
              return <tr key={pos.code}>
                <td className={dtTd}><div>{pos.name}</div><div className={muted}>{pos.code} · {pos.path ?? 'Без пути'}</div></td>
                <td className={dtTd}><div>{info.target?.name ?? (link ? 'Связь сохранена' : '—')}</div>
                  {info.target && <div className={muted}>{info.target.type} · ID {info.target.id}</div>}</td>
                <td className={dtTd}><div>{info.status}</div>
                  <div className={muted}>{[info.sourceProblem, info.localProblem].filter(Boolean).join(' · ')}</div></td>
                <td className={dtTd}><Button variant="text" aria-label={'Открыть ' + pos.code} onClick={() => show(pos.code)}>Открыть</Button></td>
              </tr>;
            })}</tbody>
          </table>
        </div> : <div className={card}>{blank}</div>}
        <SideSheet variant="modal" open={!!current} onClose={clearSelection} title="Позиция УНФ">
          {details}
        </SideSheet>
      </>}
    </main>
  </>;
}

function PositionRow({ position, link, catalog, active, show }: {
  position: Position; link?: string; catalog: boolean; active: boolean; show: () => void;
}) {
  const info = describe(position, link, catalog);
  return <li className={active ? 'bg-secondary-container text-on-secondary-container' : ''}>
    <Button id={position.code} multiline className="w-full justify-start py-2 text-start"
      aria-label={'Открыть ' + position.code} aria-pressed={active} onClick={show}>
      <span className="flex w-full items-center gap-2">
        <span className="min-w-0 flex-1">
          <span className="block text-title-small">{position.name}</span>
          <span className="block text-body-small text-on-surface-variant">{position.code} · {position.unit} · {info.status}</span>
        </span>
        <Icon icon={ChevronRight} size={18} className="shrink-0" />
      </span>
    </Button>
  </li>;
}
