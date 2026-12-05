import { useEffect, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useCan } from '@/shared/api/access';
import {
  deviceAccessRefused, deviceDeskKey, deviceEmployeeLabel, deviceReasonLabel, readDeviceDesk,
  type DeviceDeskResponse, type DeviceEmployee, type OfficeDevice,
} from '@/shared/api/workDeviceReplacement';
import { WORK_SUMMARY_KEY } from '@/shared/api/workSummary';
import { formatCount, formatDate, formatDateTime, formatDateTimeSeconds } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button, LinkButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { apiError } from '@/shared/utils/apiError';
import { DeviceInviteDialog, DeviceRevokeDialog } from './DeviceDeskDialogs';
import { DeviceReplacement } from './DeviceReplacement';

const dayMs = 86_400_000;
const shortId = (id: string) => id.slice(-8).toUpperCase();

function statusOf(device: OfficeDevice, now: number) {
  if (device.replacedById) return `Допуск передан устройству ${shortId(device.replacedById)}`;
  if (device.revokedAt) return device.reason ? `Отозвано · ${deviceReasonLabel[device.reason]}` : 'Отозвано';
  return Date.parse(device.expiresAt) <= now ? 'Сессия истекла' : 'Допуск действует';
}

function canRevoke(device: OfficeDevice, serverNow: string) {
  return !device.replacedById && (!device.revokedAt
    || !!device.deliveryUntil && Date.parse(device.deliveryUntil) > Date.parse(serverNow));
}

function latestContact(devices: OfficeDevice[]) {
  return devices.reduce<string | null>((latest, device) => {
    const contact = device.observation?.lastContactAt;
    return contact && (!latest || Date.parse(contact) > Date.parse(latest)) ? contact : latest;
  }, null);
}

function DeviceDetails({ device, desk }: { device: OfficeDevice; desk: DeviceDeskResponse }) {
  const observation = device.observation;
  const now = Date.parse(desk.serverNow);
  const stale = observation && now - Date.parse(observation.observedAt) >= dayMs;
  const oldest = observation?.oldestPendingDate;
  const ageDays = oldest && Math.floor((Date.parse(desk.today) - Date.parse(oldest)) / dayMs);
  const oldestText = oldest && typeof ageDays === 'number' && ageDays >= 0
    ? `${formatDate(oldest)} · ${formatCount(ageDays)} дн.` : oldest && formatDate(oldest);
  const fields = [
    ['Версия сборки приложения', observation?.apkVersionCode ?? 'Не получена'],
    ['Последний контакт с сервером', observation ? formatDateTimeSeconds(observation.lastContactAt) : 'Контакт не зарегистрирован'],
    ['Ожидают отправки', observation ? (observation.pendingReports === 0
      ? '0 · подтверждено устройством' : formatCount(observation.pendingReports)) : 'Неизвестно'],
    ['Самый старый отчёт', oldestText || '—'],
    ['Очередь измерена на телефоне', observation ? formatDateTimeSeconds(observation.observedAt) : 'Замеров ещё нет'],
    ['Снимок получен сервером', observation ? formatDateTimeSeconds(observation.receivedAt) : '—'],
  ];
  return <section className="space-y-3" aria-label={`Устройство ${shortId(device.deviceId)}`}>
    <div>
      <h3 className="text-title-medium">Устройство · {shortId(device.deviceId)}</h3>
      <p className="text-label-large text-on-surface-variant">
        {statusOf(device, now)} · версия записи {device.version}
      </p>
      {device.deliveryUntil && now < Date.parse(device.deliveryUntil) && <p className="text-body-small">
        Досылка до {formatDateTime(device.deliveryUntil)}
      </p>}
    </div>
    {stale && <Banner tone="warning">Сведения об очереди устарели. Показано последнее измерение телефона.</Banner>}
    <dl className="grid gap-3 sm:grid-cols-2">
      {fields.map(([label, value]) => <div key={label}>
        <dt className="text-label-medium text-on-surface-variant">{label}</dt>
        <dd className="text-body-medium">{value}</dd>
      </div>)}
    </dl>
  </section>;
}

export function DeviceDesk({ employee, onClose }: { employee: DeviceEmployee; onClose?: () => void }) {
  const queryClient = useQueryClient();
  const region = useRef<HTMLElement>(null);
  const focusOnOpen = Boolean(onClose);
  useEffect(() => { if (focusOnOpen) region.current?.focus(); }, [focusOnOpen]);
  const desk = useQuery({
    queryKey: deviceDeskKey(employee.employeeId),
    queryFn: ({ signal }) => readDeviceDesk(employee.employeeId, signal),
    retry: false,
    gcTime: 0,
    refetchInterval: 15_000,
  });
  const data = desk.isError ? undefined : desk.data;
  const refresh = async () => {
    void queryClient.invalidateQueries({ queryKey: WORK_SUMMARY_KEY });
    const result = await desk.refetch();
    return result.isError ? undefined : result.data;
  };
  const recheckAccess = () => {
    void queryClient.resetQueries({ queryKey: deviceDeskKey(employee.employeeId), exact: true });
  };

  return <section ref={region} tabIndex={-1} className="space-y-4" aria-label="Карточка устройств">
    <header className="flex flex-wrap items-start justify-between gap-2">
      <h3 className="text-title-large">{deviceEmployeeLabel(employee)} · Устройства</h3>
      <div className="flex flex-wrap gap-2">
        <Button variant="text" disabled={desk.isFetching} onClick={() => void refresh()}>Обновить устройства</Button>
        {onClose && <Button variant="text" onClick={onClose}>Закрыть карточку</Button>}
      </div>
    </header>
    {desk.isPending && <p role="status" className="text-body-medium">Читаем устройства…</p>}
    {desk.isError && (deviceAccessRefused(desk.error)
      ? <Banner tone="warning">Управление устройствами недоступно. {apiError(desk.error, '')}</Banner>
      : <Banner tone="error">{apiError(desk.error, 'Устройства получить не удалось.')}</Banner>)}
    {data && <DeviceDeskContent key={employee.employeeId} employee={employee} data={data} fetching={desk.isFetching}
      refresh={refresh} recheckAccess={recheckAccess} />}
  </section>;
}

function DeviceDeskContent({ employee, data, fetching, refresh, recheckAccess }: {
  employee: DeviceEmployee; data: DeviceDeskResponse; fetching: boolean;
  refresh: () => Promise<DeviceDeskResponse | undefined>; recheckAccess: () => void;
}) {
  const { permission } = useCan();
  const [dialog, setDialog] = useState<{ kind: 'invite' } | { kind: 'replace'; id: string }
    | { kind: 'revoke'; device: OfficeDevice; desk: DeviceDeskResponse }>();
  const close = () => setDialog(undefined);
  const lastContact = latestContact(data.devices);
  const revocations = data.devices.filter((device): device is OfficeDevice & { revokedAt: string } => device.revokedAt !== null)
    .sort((a, b) => Date.parse(b.revokedAt) - Date.parse(a.revokedAt));
  const prepareRevoke = async (deviceId: string) => {
    const latest = await refresh();
    const device = latest?.devices.find(row => row.deviceId === deviceId);
    if (latest && device && canRevoke(device, latest.serverNow))
      setDialog({ kind: 'revoke', device, desk: latest });
  };

  return <>
    <p className="text-body-medium text-on-surface-variant">
      {lastContact ? `Последний контакт · ${formatDateTimeSeconds(lastContact)}` : 'Контакт не зарегистрирован'}
    </p>
    {data.canInvite && <Button variant="filled" onClick={() => setDialog({ kind: 'invite' })}>Пригласить устройство</Button>}
    {!data.devices.length && <p className="text-body-medium">У сотрудника пока нет зарегистрированных устройств.</p>}
    {data.devices.map(device => <Card key={device.deviceId} variant="filled" className="space-y-3">
      <DeviceDetails device={device} desk={data} />
      <div className="flex flex-wrap gap-2">
        {device.canReplace && <Button variant="outlined" disabled={fetching}
          onClick={() => setDialog({ kind: 'replace', id: device.deviceId })}>Заменить допуск</Button>}
        {canRevoke(device, data.serverNow) && <Button variant="outlined" disabled={fetching}
          onClick={() => void prepareRevoke(device.deviceId)}>Отозвать устройство</Button>}
      </div>
    </Card>)}
    <section className="space-y-2" aria-label="Журнал устройств">
      <h3 className="text-title-medium">Последние отзывы</h3>
      {revocations?.length ? <ul className="space-y-1">
        {revocations.map(device => <li key={device.deviceId} className="text-body-medium">
          {formatDateTime(device.revokedAt)} · Устройство {shortId(device.deviceId)} · {device.reason
            ? deviceReasonLabel[device.reason] : 'Отозвано'}
        </li>)}
      </ul> : <p className="text-body-medium text-on-surface-variant">Отзывов пока нет.</p>}
      {permission('core.audit.read') && <LinkButton href="/activity">Открыть журнал действий</LinkButton>}
    </section>
    {dialog?.kind === 'invite' && data.canInvite && <DeviceInviteDialog employee={employee}
      onClose={close} onAccessRefused={recheckAccess} />}
    {dialog?.kind === 'replace' && <DeviceReplacement employee={employee} initialDeviceId={dialog.id}
      onClose={() => { close(); void refresh(); }} onAccessRefused={recheckAccess} />}
    {dialog?.kind === 'revoke' && <DeviceRevokeDialog device={dialog.device} desk={dialog.desk}
      liveDevice={data.devices.find(device => device.deviceId === dialog.device.deviceId)}
      onClose={close} onChanged={() => { close(); void refresh(); }} onAccessRefused={recheckAccess}>
      <DeviceDetails device={dialog.device} desk={dialog.desk} />
    </DeviceRevokeDialog>}
  </>;
}
