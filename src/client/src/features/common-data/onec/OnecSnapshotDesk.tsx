import { useEffect, useMemo, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import {
  OnecContextChanged, onecStatusKey, useOnecMissing, useOnecSnapshot, type OnecContext,
} from '@/shared/api/onecNomenclature';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ListDetailShell } from '@/shared/ui/ListDetailShell';
import { useListDetailView } from '@/shared/ui/listDetailView';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { OnecBranchFilter } from './OnecBranchFilter';
import { OnecPositionDetail } from './OnecPositionDetail';
import { onecError, onecHttpStatus } from './onecErrors';
import { externalIssue, externalStatus, matchesBranch, nodeName, snapshotIndex, targetIssue } from './onecSnapshot';

const pageSize = 100;
const views = [
  ['all', 'Все позиции'], ['unlinked', 'Без связи'], ['review', 'К разбору'], ['missing', 'Пропали из снимка'],
] as const;
type View = typeof views[number][0];

export function OnecSnapshotDesk({ context, catalog, canMatch, report }: {
  context: OnecContext; catalog: boolean; canMatch: boolean;
  report: (text: string, tone: 'error' | 'success') => void;
}) {
  const [branch, setBranch] = useState('');
  const [view, setView] = useState<View>('all');
  const [query, setQuery] = useState('');
  const [selected, setSelected] = useState('');
  const [page, setPage] = useState(0);
  const layout = useListDetailView();
  const listHeading = useRef<HTMLHeadingElement>(null);
  const detailHeading = useRef<HTMLDivElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  const client = useQueryClient();
  const snapshot = useOnecSnapshot(context, catalog);
  const missing = useOnecMissing(context, catalog, view === 'missing');
  const active = view === 'missing' ? missing : snapshot;

  const { hasNextPage, fetchNextPage, isFetching, isError } = snapshot;
  useEffect(() => {
    if (hasNextPage && !isFetching && !isError) void fetchNextPage();
  }, [hasNextPage, fetchNextPage, isFetching, isError]);

  const { hasNextPage: hasMissing, fetchNextPage: fetchMissing, isFetching: fetchingMissing, isError: missingError } = missing;
  useEffect(() => {
    if (view === 'missing' && hasMissing && !fetchingMissing && !missingError) void fetchMissing();
  }, [view, hasMissing, fetchMissing, fetchingMissing, missingError]);

  const { error } = active;
  useEffect(() => {
    if (error instanceof OnecContextChanged || onecHttpStatus(error) === 409) {
      void client.invalidateQueries({ queryKey: onecStatusKey });
    }
  }, [client, error]);

  const index = useMemo(() => snapshotIndex(snapshot.data?.pages.flatMap(part => part.items) ?? []), [snapshot.data]);
  const needle = query.trim().toLocaleLowerCase('ru');
  const rows = useMemo(() => {
    if (view === 'missing') return (missing.data?.pages.flatMap(part => part.items) ?? [])
      .filter(row => row.refKey.toLowerCase().includes(needle))
      .map(row => ({ id: row.refKey, name: row.refKey, hint: targetIssue(row.hasMatch, row.target) || 'Сохранённая связь' }));
    return index.positions.filter(row => {
      if (!matchesBranch(row, branch, index)) return false;
      if (view === 'unlinked' && (row.hasMatch || externalStatus(row) !== 'eligible')) return false;
      if (view === 'review' && !externalIssue(externalStatus(row)) && !targetIssue(row.hasMatch, row.match)) return false;
      return [row.description, row.code, row.article].some(value => value?.toLocaleLowerCase('ru').includes(needle)) || !needle;
    }).map(row => ({
      id: row.refKey, name: nodeName(row),
      hint: [row.code, externalIssue(externalStatus(row)), targetIssue(row.hasMatch, row.match),
        row.hasMatch ? row.match?.name : 'Без связи'].filter(Boolean).join(' · '),
    }));
  }, [branch, index, missing.data, needle, view]);

  const selectedNode = index.positions.find(node => node.refKey === selected);
  const currentPage = Math.min(page, Math.max(0, Math.ceil(rows.length / pageSize) - 1));
  const incomplete = active.isPending || active.hasNextPage;

  function showList(pageNumber: number) {
    setPage(pageNumber);
    setSelected('');
    layout.showList();
  }

  function show(id: string) {
    opener.current = document.activeElement as HTMLElement | null;
    setSelected(id);
    layout.showDetail();
    requestAnimationFrame(() => detailHeading.current?.focus());
  }

  function backToList() {
    showList(currentPage);
    requestAnimationFrame(() => {
      if (opener.current?.isConnected) opener.current.focus();
      else listHeading.current?.focus();
    });
  }

  const empty = view === 'missing'
    ? 'Сохранённые связи отсутствующих позиций не найдены.'
    : index.positions.length ? 'Позиции по заданным условиям не найдены.' : 'Полный снимок не содержит позиций.';

  return <section aria-label="Полный снимок 1С" className="space-y-4">
    <div className="flex flex-wrap items-center gap-3">
      <div className="min-w-0 flex-1 basis-65">
        <TextField label={view === 'missing' ? 'Поиск по ключу 1С' : 'Поиск по названию, коду или артикулу 1С'}
          density="dense" value={query} onChange={event => { setQuery(event.target.value); showList(0); }} />
      </div>
      <Select label="Показать" density="dense" value={view} onValueChange={value => {
        if (value === 'missing' || view === 'missing') setQuery('');
        setView(value as View); showList(0);
      }}>
        {views.map(([key, title]) => <SelectItem key={key} value={key}>{title}</SelectItem>)}
      </Select>
      {view !== 'missing' && <OnecBranchFilter branches={index.branches} branch={branch}
        onPick={value => { setBranch(value); showList(0); }} />}
    </div>
    {active.isError
      ? <Banner tone="error" actions={[{ label: 'Повторить чтение', onClick: () => {
        if (active.isFetchNextPageError) void active.fetchNextPage();
        else void active.refetch();
      } }]}>{onecError(active.error, 'Не удалось загрузить список')}
        {incomplete && ' Показаны неполные результаты.'}</Banner>
      : incomplete && <p role="status" className="text-body-medium text-on-surface-variant">
        Загружаем страницы. Результаты пока неполные.
      </p>}
    <ListDetailShell title="Позиции 1С" view={{ ...layout, showList: backToList }} embedded
      nav={<Card variant="outlined">
        <h2 ref={listHeading} tabIndex={-1} className="text-title-medium">
          {view === 'missing' ? 'Связи отсутствующих позиций' : 'Позиции 1С'} · {rows.length}
        </h2>
        <div className={LIST_CONTAINER}>
          {rows.slice(currentPage * pageSize, (currentPage + 1) * pageSize).map(row =>
            <ListItem key={row.id} headline={row.name} supporting={row.hint || undefined} selected={row.id === selected}
              onClick={() => show(row.id)} />)}
        </div>
        {!rows.length && !incomplete && !active.isError && <p className="text-body-medium">{empty}</p>}
        {(currentPage > 0 || (currentPage + 1) * pageSize < rows.length) && <div className="flex flex-wrap items-center gap-2">
          <Button disabled={!currentPage} onClick={() => showList(currentPage - 1)}>Предыдущая страница</Button>
          <span className="text-body-small">Страница {currentPage + 1} из {Math.ceil(rows.length / pageSize)}</span>
          <Button disabled={(currentPage + 1) * pageSize >= rows.length}
            onClick={() => showList(currentPage + 1)}>Следующая страница</Button>
        </div>}
      </Card>}
      detail={<div className="w-full @2xl/ld:pl-4">
        <Card variant="outlined">
          <div ref={detailHeading} tabIndex={-1}>
            {selected ? <OnecPositionDetail key={context.generationId + ':' + selected} context={context} refKey={selected}
              node={selectedNode} ancestry={selectedNode && index.path(selectedNode)}
              unit={selectedNode?.unitKey ? (index.units.get(selectedNode.unitKey)?.description ?? undefined) : undefined}
              catalog={catalog} canMatch={canMatch} report={report} onRemovedMissing={backToList} />
              : <p className="text-body-medium text-on-surface-variant">Выберите позицию, чтобы увидеть путь и связь.</p>}
          </div>
        </Card>
      </div>} />
  </section>;
}
