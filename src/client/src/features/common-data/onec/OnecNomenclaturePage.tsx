import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { useCan } from '@/shared/api/access';
import {
  isActiveAttempt, ONEC_NOMENCLATURE_MATCH, ONEC_NOMENCLATURE_REFRESH, onecStatusKey, refreshOnec,
  useOnecAttempts, useOnecStatus, type OnecStatus,
} from '@/shared/api/onecNomenclature';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { useDocumentTitle } from '@/shared/ui/DocumentTitle';
import { Icon } from '@/shared/ui/Icon';
import { ArrowBack, Refresh } from '@/shared/ui/icons';
import { PageHeader } from '@/shared/ui/PageHeader';
import { formatDateTime } from '@/shared/format/format';
import { OnecSnapshotDesk } from './OnecSnapshotDesk';
import { onecError } from './onecErrors';

export function OnecNomenclaturePage() {
  useDocumentTitle('Сопоставление с 1С');
  const can = useCan();
  const catalog = can.permission('core.catalog.read');
  const canEdit = catalog && can.permission('core.catalog.edit');
  const navigate = useNavigate();
  const status = useOnecStatus();
  const client = useQueryClient();
  const [notice, setNotice] = useState<{ text: string; tone: 'error' | 'success' }>();
  const refresh = useMutation({
    mutationFn: refreshOnec,
    onSettled: async () => { await client.invalidateQueries({ queryKey: onecStatusKey }); },
    onError: error => setNotice({ text: onecError(error, 'Не удалось запустить обмен'), tone: 'error' }),
  });
  const state = status.data;
  const context = state?.sourceId && state.generationId
    ? { sourceId: state.sourceId, generationId: state.generationId } : null;

  return <div className="mx-auto max-w-7xl min-w-0 space-y-4 px-4 py-6 lg:px-7">
    <PageHeader title="Сопоставление с 1С"
      subtitle="Системная номенклатура"
      actions={catalog && <Button variant="text" icon={<Icon icon={ArrowBack} size={18} />}
        onClick={() => void navigate('/common-data')}>К системному каталогу</Button>} />
    {status.isError && <Banner tone="error"
      actions={[{ label: 'Повторить чтение', onClick: () => void status.refetch() }]}>
      {onecError(status.error, 'Не удалось прочитать состояние обмена')}
    </Banner>}
    {status.isPending && <p role="status">Загрузка состояния обмена…</p>}
    {state && <ExchangeStatus status={state}
      canRefresh={canEdit && ONEC_NOMENCLATURE_REFRESH.some(code => can.permission(code))}
      canReadHistory={can.permission('core.onec-history.read')}
      busy={refresh.isPending} onRefresh={() => { setNotice(undefined); refresh.mutate(); }} />}
    {notice && <Banner tone={notice.tone}>{notice.text}</Banner>}
    {context && <OnecSnapshotDesk key={context.sourceId} context={context}
      catalog={catalog} canMatch={canEdit && ONEC_NOMENCLATURE_MATCH.some(code => can.permission(code))}
      report={(text, tone) => setNotice({ text, tone })} />}
  </div>;
}

const attemptNames = {
  Queued: 'в очереди', Running: 'выполняется', Succeeded: 'завершилась успешно',
  Failed: 'завершилась ошибкой', Interrupted: 'прервана', Cancelled: 'отменена',
};

function ExchangeStatus({ status, canRefresh, canReadHistory, busy, onRefresh }: {
  status: OnecStatus; canRefresh: boolean; canReadHistory: boolean; busy: boolean; onRefresh: () => void;
}) {
  const attempt = status.lastAttempt;
  const active = isActiveAttempt(attempt);
  const previous = useOnecAttempts(status.sourceId, active && canReadHistory);
  const completed = active ? canReadHistory && previous.data?.find(item => !isActiveAttempt(item)) : attempt;
  return <Card variant="outlined">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div className="min-w-0 space-y-1">
        <h2 className="text-title-medium">Источник 1С</h2>
        <p className="break-all text-body-medium">{[status.profile, status.sourceId].filter(Boolean).join(' · ') || 'Источник не настроен'}</p>
        <p className="text-body-medium">{status.lastSucceededAt
          ? 'Полный снимок · ' + formatDateTime(status.lastSucceededAt) : 'Полного снимка ещё нет'}</p>
        {active && <p role="status" className="text-body-medium">Текущая попытка · {attemptNames[attempt!.status]}</p>}
        {completed && <p className="text-body-medium">
          Последняя завершённая попытка · {attemptNames[completed.status]} · {formatDateTime(completed.finishedAt ?? completed.createdAt)}
        </p>}
      </div>
      {canRefresh && <Button variant="tonal" icon={<Icon icon={Refresh} size={18} />} onClick={onRefresh}
        loading={busy} disabled={!status.enabled || !status.sourceId || active}>Обновить снимок</Button>}
    </div>
    {!status.enabled && <Banner tone="info">{status.generationId
      ? 'Подключение выключено. Можно работать с сохранённым снимком.' : 'Подключение выключено.'}</Banner>}
    {completed && completed.status !== 'Succeeded' && <Banner tone={completed.status === 'Failed' ? 'error' : 'warning'}>
      Попытка обновления {attemptNames[completed.status]}{completed.errorCode && completed.errorCode !== 'access-revoked'
        ? ' (' + completed.errorCode + ')' : ''}.
      {completed.errorCode === 'access-revoked' && ' Права инициатора на обновление снимка отозваны.'}
      {status.generationId && ' Доступен последний полный снимок.'}
    </Banner>}
  </Card>;
}
