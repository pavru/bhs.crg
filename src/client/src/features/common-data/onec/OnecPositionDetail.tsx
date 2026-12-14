import { useState } from 'react';
import { useMutation, useQueryClient, type InfiniteData } from '@tanstack/react-query';
import {
  detailKey, missingKey, onecStatusKey, snapshotKey, targetsKey, useOnecDetail, writeOnecMatch,
  type OnecContext, type OnecDetail, type OnecNode,
} from '@/shared/api/onecNomenclature';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { OnecTargetPicker } from './OnecTargetPicker';
import { onecError, onecHttpStatus } from './onecErrors';
import { externalIssue, nodeName, targetIssue } from './onecSnapshot';

interface Props {
  context: OnecContext;
  refKey: string;
  node?: OnecNode;
  ancestry?: { ancestors: OnecNode[]; incomplete: boolean };
  unit?: string;
  catalog: boolean;
  canMatch: boolean;
  report: (text: string, tone: 'error' | 'success') => void;
  onRemovedMissing: () => void;
}

export function OnecPositionDetail({ context, refKey, node, ancestry, unit, catalog, canMatch, report, onRemovedMissing }: Props) {
  const client = useQueryClient();
  const detail = useOnecDetail(context, refKey, catalog);
  const [dialog, setDialog] = useState<{ kind: 'choose' | 'remove'; detail: OnecDetail }>();
  const write = useMutation({
    mutationFn: ({ seen, id }: { seen: OnecDetail; id: string | null }) => writeOnecMatch(seen, id),
  });

  async function submit(seen: OnecDetail, id: string | null) {
    try {
      const updated = await write.mutateAsync({ seen, id });
      await client.cancelQueries({ queryKey: detailKey(context, refKey, catalog) });
      client.setQueryData(detailKey(context, refKey, catalog), updated);
      if (updated.externalStatus === 'missing' || (id === null && !node)) {
        // Снятая связь с отсутствующей или непригодной позицией сдвигает offset списка разбора.
        await client.resetQueries({ queryKey: missingKey(context, catalog), exact: true });
        onRemovedMissing();
      } else {
        const queryKey = snapshotKey(context, catalog);
        await client.cancelQueries({ queryKey, exact: true });
        const snapshot = client.setQueryData<InfiniteData<{ items: OnecNode[] }>>(queryKey, data => data && ({
          ...data, pages: data.pages.map(page => ({
            ...page, items: page.items.map(item => item.kind === 'Nomenclature' && item.refKey === refKey
              ? { ...item, hasMatch: updated.hasMatch, match: updated.target } : item),
          })),
        }));
        // При смене поколения деталь может быть доступна до первой страницы списка.
        if (!snapshot) void client.refetchQueries({ queryKey, exact: true, type: 'active' });
      }
      report(id ? 'Связь сохранена.' : 'Связь снята.', 'success');
    } catch (error) {
      if (onecHttpStatus(error) !== 409) throw new Error(onecError(error, 'Не удалось сохранить изменение'), { cause: error });
      setDialog(undefined);
      report(onecError(error, 'Данные сопоставления изменились, перечитываем позицию.'), 'error');
      await Promise.all([
        client.invalidateQueries({ queryKey: onecStatusKey }),
        client.invalidateQueries({ queryKey: detailKey(context, refKey, catalog) }),
        client.invalidateQueries({ queryKey: snapshotKey(context, catalog) }),
        client.invalidateQueries({ queryKey: missingKey(context, catalog) }),
        client.invalidateQueries({ queryKey: targetsKey, refetchType: 'none' }),
      ]);
    }
  }

  const item = detail.data;
  const sourceProblem = item && externalIssue(item.externalStatus);
  const localProblem = item && targetIssue(item.hasMatch, catalog ? item.target : null);
  const target = catalog ? item?.target : null;
  const name = node ? nodeName(node) : refKey;
  function refreshDetail() {
    void client.invalidateQueries({ queryKey: onecStatusKey });
    void detail.refetch();
  }
  return <section className="space-y-4" aria-label="Детали позиции">
    <div>
      {(node?.code || unit || node?.article) && <p className="text-body-medium text-on-surface-variant">
        {[node?.code, unit, node?.article].filter(Boolean).join(' · ')}
      </p>}
      <h2 className="break-words text-title-large">{name}</h2>
      {node && <p className="break-words text-body-medium text-on-surface-variant">
        {[...(ancestry?.ancestors ?? []), node].map(nodeName).join(' / ')}
        {ancestry?.incomplete && ' · Путь восстановлен частично'}
      </p>}
    </div>
    {detail.isPending && <p role="status">Загрузка связи…</p>}
    {detail.isError && <Banner tone="error"
      actions={[{ label: 'Перечитать', onClick: refreshDetail }]}>
      {onecHttpStatus(detail.error) === 404 ? 'Позиция или сохранённая связь больше недоступна.'
        : onecError(detail.error, 'Не удалось загрузить связь')}
    </Banner>}
    {item && <>
      {(sourceProblem || localProblem) && <Banner tone="warning">
        {sourceProblem && <div>{sourceProblem}</div>}
        {localProblem && <div>{localProblem}</div>}
      </Banner>}
      <div className="space-y-2 border-y border-outline-variant py-4">
        <h3 className="text-title-small">Карточка BHS.CRG</h3>
        {target ? <>
          {target.name && <p className="text-body-medium">{target.name}</p>}
          <p className="break-words text-body-medium text-on-surface-variant">
            {[target.type, 'ID ' + target.localPositionId].filter(Boolean).join(' · ')}
          </p>
        </> : <p className="text-body-medium">{item.hasMatch ? 'Связь сохранена' : 'Связь не назначена'}</p>}
      </div>
      {canMatch && !detail.isError && <div className="flex flex-wrap gap-2">
        {catalog && item.externalStatus === 'eligible' && <Button variant="filled" disabled={detail.isFetching || write.isPending}
          onClick={() => setDialog({ kind: 'choose', detail: item })}>{item.hasMatch ? 'Изменить связь' : 'Назначить связь'}</Button>}
        {item.hasMatch && <Button variant="outlined" disabled={detail.isFetching || write.isPending}
          onClick={() => setDialog({ kind: 'remove', detail: item })}>Снять связь</Button>}
      </div>}
    </>}
    {canMatch && catalog && dialog?.kind === 'choose' && <OnecTargetPicker
      currentId={dialog.detail.target?.localPositionId} initialQuery={node?.description ?? ''}
      onClose={() => setDialog(undefined)} busy={write.isPending}
      onSave={async id => { await submit(dialog.detail, id); setDialog(undefined); }} />}
    {canMatch && dialog?.kind === 'remove' && <ConfirmDialog open
      onOpenChange={open => { if (!open) setDialog(undefined); }}
      title="Снять сохранённую связь?" description={name} confirmLabel="Подтвердить снятие"
      errorTitle="Не удалось снять связь" onConfirm={() => submit(dialog.detail, null)} />}
  </section>;
}
