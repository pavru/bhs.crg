import { useEffect, useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { StatusText } from '@/shared/ui/StatusText';
import { LineEditor, LineSummary } from './Line';
import {
  apply, blank, concurrent, differences, fromTask, losesLink, overall, same, seed, types,
  type Line, type Scenario, type Snapshot, type Variant,
} from './model';

export type Network = 'online' | 'offline' | 'conflict' | 'closed';
export const reportKey = (variant: Variant, scenario: Scenario) => `work66/${variant}/${scenario}`;
function restore(key: string, field: boolean, scenario: Scenario) {
  try {
    const raw = field && localStorage.getItem(key);
    if (raw) return JSON.parse(raw) as Snapshot;
  } catch { /* The demo can still run when storage is disabled. */ }
  return seed(scenario);
}

export function ReportDemo({ variant, scenario, field, network }: {
  variant: Variant; scenario: Scenario; field: boolean; network: Network;
}) {
  const key = reportKey(variant, scenario);
  const [snapshot, setSnapshot] = useState(() => restore(key, field, scenario));
  const { report, job } = snapshot;
  const [rows, setRows] = useState<Line[]>();
  const [selected, setSelected] = useState<Line>();
  const [deleteRow, setDeleteRow] = useState<Line>();
  const [cancelOpen, setCancelOpen] = useState(false);
  const [confirm, setConfirm] = useState(false);
  const [review, setReview] = useState(false);
  const [queue, setQueue] = useState(false);
  const [compare, setCompare] = useState(false);
  const [notice, setNotice] = useState('');
  const [replay, setReplay] = useState(false);
  const hasSections = scenario !== 'plain';
  const changed = rows !== undefined && !same(report.rows, rows);
  const editLabel = report.status === 'Принят' ? 'Исправить отчёт' : 'Редактировать отчёт';

  useEffect(() => {
    if (field) {
      try { localStorage.setItem(key, JSON.stringify(snapshot)); } catch { /* Demo storage is optional. */ }
    }
  }, [snapshot, key, field]);

  function finish() { setRows(undefined); setSelected(undefined); setReview(false); setConfirm(false); }
  function start() {
    setNotice('');
    setRows(report.rows);
    setReplay(false);
  }
  function submit() {
    if (!rows || report.closed) return;
    if (!changed) {
      setNotice('Состав не изменился. Статус и версия прежние.');
      finish();
      return;
    }
    if (field) {
      setSnapshot({ report, job: { state: 'queued', rows, base: report.rows,
        retry: replay, time: new Date().toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' }) } });
      setQueue(false);
    } else {
      setSnapshot({ report: apply(report, rows) });
      setNotice('Изменения сохранены.');
    }
    finish();
  }
  function deliver() {
    if (!job || job.state !== 'queued' || network === 'offline') return;
    if (network === 'closed') {
      setSnapshot({ report: { ...report, closed: true }, job: { ...job, state: 'refused' } });
    } else if (network === 'conflict' && !job.retry) {
      setSnapshot({ report: concurrent(report), job: { ...job, state: 'conflict' } });
    } else {
      setSnapshot({ report: apply(report, job.rows) });
      setNotice('Изменения доставлены. Показана версия сервера.');
      setQueue(false);
    }
  }
  function resolve() {
    if (!job) return;
    const addedByServer = report.rows.filter(row => !job.base.some(item => item.id === row.id));
    const merged = [
      ...job.rows.map(row => {
        const original = job.base.find(item => item.id === row.id);
        const remote = report.rows.find(item => item.id === row.id);
        return original && remote && same([original], [row]) ? remote : row;
      }),
      ...addedByServer,
    ];
    setRows(merged);
    setQueue(false);
    setCompare(false);
    setReplay(true);
  }

  const editor = selected && <Card title={rows?.some(row => row.id === selected.id) ? 'Реквизиты работы' : 'Новая строка'}>
    <LineEditor key={selected.id} row={selected} hasSections={hasSections} cancel={() => setSelected(undefined)}
      save={next => {
        setRows(current => current?.some(row => row.id === next.id)
          ? current.map(row => row.id === next.id ? next : row) : [...current ?? [], next]);
        setSelected(undefined);
      }} />
  </Card>;
  const isolated = variant === 'a' && field && Boolean(selected);
  const list = rows ?? report.rows;

  return <section className={`w66-report ${field ? 'w66-field' : 'w66-web'}`} aria-label={field ? 'BHS.CRG Field' : 'Веб'}>
    <header className="w66-appbar">
      <span>{field ? 'BHS.CRG Field' : 'BHS.CRG / Учёт работ'}</span>
      {field && <span className="text-label-medium">{network === 'offline' ? 'Без сети' : 'В сети'}</span>}
    </header>
    <div className="w66-content w66-stack">
      <div className="w66-heading">
        <p className="w66-kicker">{queue ? 'ДОСТАВКА' : rows ? 'МОИ ОТЧЁТЫ / РЕДАКТОР' : 'МОИ ОТЧЁТЫ / СМЕНА'}</p>
        <h2>{queue ? 'Очередь Field' : isolated ? 'Работа' : rows && report.status === 'Принят' ? 'Исправление отчёта' : 'Сменный отчёт'}</h2>
        <p className="w66-muted">№ 0418 · {hasSections ? 'ЖК Маяк' : 'ТП Северная'}<br />9 декабря · Дневная · Иван Соколов</p>
        <div className="w66-actions">
          <StatusText tone={report.status === 'Принят' ? 'success' : 'primary'}>{report.status} · вер. {report.version}</StatusText>
          {report.mark && <StatusText tone="warning">{report.mark}</StatusText>}
        </div>
      </div>
      {notice && <Banner tone="success">{notice}</Banner>}
      {report.closed && <Banner tone={job ? 'error' : 'warning'}>
        Период закрыт. Обычная правка недоступна. Для исправления нужна отдельная версия с причиной.
      </Banner>}
      {rows && report.status === 'Принят' && <Banner tone="warning">
        Изменение состава вернёт этот отчёт в приёмку{field ? ' после доставки на сервер' : ''}. Стройка, дата и смена не меняются.
      </Banner>}
      {job && !queue && !rows && <Banner tone={job.state === 'queued' ? 'info' : 'error'}
        actions={[{ label: 'Открыть очередь', onClick: () => setQueue(true) }]}>
        {job.state === 'queued' ? 'Сохранено на устройстве. Ожидает отправки.'
          : job.state === 'conflict' ? 'Конфликт версий. Ваш ввод сохранён на устройстве.'
            : 'Доставка отклонена. Ваш ввод сохранён на устройстве.'}
      </Banner>}
      {queue && <Card title={job ? 'Исправление отчёта № 0418' : 'Нет ожидающих операций'}>
        {job && <div className="w66-stack">
          <StatusText tone={job.state === 'queued' ? 'primary' : 'error'}>{job.state === 'queued'
            ? 'Ожидает отправки' : job.state === 'conflict' ? 'Конфликт версий' : 'Отказ · период закрыт'}</StatusText>
          <p>Сохранено в {job.time}. {job.state === 'queued' ? 'Серверный состав ещё не изменился.' : 'Правки не доставлены.'}</p>
          <ul className="w66-diff">{differences(job.base, job.rows).map(item => <li key={item}>{item}</li>)}</ul>
          {job.state === 'queued' && (network === 'offline' ? <p>Нет сети. Для отправки восстановите связь.</p>
            : <Button onClick={deliver}>Синхронизировать</Button>)}
          {job.state !== 'queued' && <Button variant="tonal" onClick={() => setCompare(!compare)}>
            {compare ? 'Скрыть сравнение' : job.state === 'conflict' ? 'Перечитать и сравнить' : 'Посмотреть сохранённый ввод'}
          </Button>}
          {compare && <div className="w66-stack">
            <h3 className="text-title-medium">Ваш сохранённый состав</h3>
            {job.rows.map(row => <div key={row.id}><LineSummary row={row} /></div>)}
            {job.state === 'conflict' && <>
              <h3 className="text-title-medium">Текущий состав на сервере</h3>
              {report.rows.map(row => <div key={row.id}><LineSummary row={row} /></div>)}
              <Banner tone="warning">При продолжении ваши изменения строк сохранятся, включая удаления.
                Новые строки менеджера останутся. Проверьте перечень перед новым сохранением.</Banner>
              <Button onClick={resolve}>Продолжить с моими изменениями</Button>
            </>}
          </div>}
        </div>}
      </Card>}
      {!queue && (review && rows ? <Card title="Шаг 2 из 2 · Сверка состава">
        <ul className="w66-diff">{differences(report.rows, rows).map(item => <li key={item}>{item}</li>)}</ul>
        {!changed && <p>Изменений нет. Отчёт не вернётся в приёмку.</p>}
        {changed && report.status === 'Принят' && <p>Результат {field ? 'после доставки' : 'сохранения'} — «Подан · Изменение принятого».</p>}
      </Card> : <>
        {rows && variant === 'c' && <p className="w66-kicker">ШАГ 1 ИЗ 2 · СОСТАВ ОТЧЁТА</p>}
        <div className={`w66-list-layout ${variant === 'a' && !field && rows ? 'w66-split' : ''}`}>
          {!isolated && <div className={`w66-stack ${variant === 'a' ? 'w66-register' : ''}`}>
            <h3 className="text-title-medium">Работы · {list.length}</h3>
            {!list.length && <p>В отчёте нет строк.</p>}
            {list.map(row => <Card key={row.id} variant={variant === 'a' ? 'filled' : 'outlined'}
              data-testid={`row-${row.id}`}>
              <div className={variant === 'a' ? 'w66-item w66-compact' : 'w66-item'}>
                <div><LineSummary row={row} /></div>
                {rows && <div className="w66-actions">
                  <Button variant={selected?.id === row.id ? 'tonal' : 'text'} aria-expanded={selected?.id === row.id}
                    onClick={() => setSelected(selected?.id === row.id ? undefined : row)}>Изменить строку</Button>
                  <Button variant="text" onClick={() => setDeleteRow(row)}>Удалить</Button>
                </div>}
              </div>
              {variant !== 'a' && selected?.id === row.id && editor}
            </Card>)}
            {rows && <div className="w66-actions">
              <Button variant="tonal" onClick={() => setSelected(blank(hasSections ? '' : overall))}>Добавить работу</Button>
              <Button variant="outlined" disabled={rows.some(row => row.assignment?.id === 'З-186')}
                onClick={() => setSelected(fromTask(scenario, overall))}>Из задания · вся стройка</Button>
              {hasSections && <Button variant="outlined" disabled={rows.some(row => row.assignment?.id === 'З-187')}
                onClick={() => setSelected(fromTask(scenario, 'two'))}>Из задания · Корпус 2</Button>}
            </div>}
          </div>}
          {(variant === 'a' || (selected && !list.some(row => row.id === selected.id))) && editor}
        </div>
        {rows?.some(losesLink) && <Banner tone="warning">После сохранения изменённые строки потеряют связь с прежними заданиями.</Banner>}
      </>)}
    </div>
    <footer className="w66-footer w66-actions">
      {queue ? <Button variant="tonal" onClick={() => { setQueue(false); setCompare(false); }}>К отчёту</Button>
        : rows ? <>
          {review ? <Button variant="text" onClick={() => setReview(false)}>Назад к правке</Button>
            : <Button variant="text" disabled={!!selected} onClick={() => changed ? setCancelOpen(true) : finish()}>Выйти из правки</Button>}
          {!isolated && (variant === 'c' && !review
            ? <Button disabled={!!selected} onClick={() => setReview(true)}>Сверить изменения</Button>
            : <Button disabled={!!selected} onClick={() => variant !== 'c' && changed && report.status === 'Принят'
              ? setConfirm(true) : submit()}>{field ? 'Сохранить на устройстве' : 'Сохранить отчёт'}</Button>)}
        </> : <>
          {!report.closed && !job && <Button onClick={start}>{editLabel}</Button>}
          {field && <Button variant="tonal" onClick={() => setQueue(true)}>Очередь{job ? ' · 1' : ''}</Button>}
        </>}
    </footer>
    <ConfirmDialog open={!!deleteRow} onOpenChange={open => { if (!open) setDeleteRow(undefined); }}
      title="Удалить строку из отчёта?" confirmLabel="Удалить строку"
      description={deleteRow && <>{types[deleteRow.kind].name}.
        {deleteRow.assignment && ` Задание ${deleteRow.assignment.id} потеряет факт этой строки.`}
        {deleteRow.photos > 0 && ` Фото (${deleteRow.photos}) будут исключены, ожидающие фото не отправятся.`}
        {' Изменение вступит в силу после сохранения отчёта.'}</>}
      onConfirm={() => {
        setRows(current => current?.filter(row => row.id !== deleteRow?.id));
        if (selected?.id === deleteRow?.id) setSelected(undefined);
      }} />
    <ConfirmDialog open={cancelOpen} onOpenChange={setCancelOpen} title="Выйти без сохранения?"
      confirmLabel="Выйти без сохранения" description="Изменения этого открытия будут отброшены. Статус отчёта не изменится."
      onConfirm={finish} />
    <ConfirmDialog open={confirm} onOpenChange={setConfirm} title="Сохранить исправление?"
      confirmLabel={field ? 'Поставить в очередь' : 'Сохранить и вернуть в приёмку'} confirmDanger={false}
      description={field ? 'Field сохранит правку на устройстве. Отчёт вернётся в приёмку только после ответа сервера.'
        : 'Этот же отчёт вернётся в приёмку с пометкой «Изменение принятого».'} onConfirm={submit} />
  </section>;
}
