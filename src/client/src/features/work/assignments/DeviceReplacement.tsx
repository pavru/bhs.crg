import { useEffect, useState } from 'react';
import { isAxiosError } from 'axios';
import { useQuery } from '@tanstack/react-query';
import {
  deviceAccessRefused, deviceEmployeeLabel, deviceInvitationLink, deviceServerAddress, isDeviceKeyFingerprint,
  issueReplacementInvitation, listReplacementDevices, type DeviceEmployee,
  type DeviceTransport, type ReplacementDevice, type ReplacementInvitation, type ReplacementRequest,
} from '@/shared/api/workDeviceReplacement';
import { formatDateTime } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Modal, ModalAction, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { apiError } from '@/shared/utils/apiError';
import { newLocalId } from '@/shared/utils/localId';

type Attempt = { deviceId: string; version: string; request: ReplacementRequest };
type Failure = { text: string; uncertain: boolean };

const shortId = (id: string) => id.slice(-8).toUpperCase();

function deviceDescription(device: ReplacementDevice): string {
  const state = device.replacedById ? `Заменён допуском ${shortId(device.replacedById)}`
    : device.reason === 'lost' ? 'Отозван по утере'
    : device.reason === 'dismissal' ? 'Отозван по увольнению'
    : device.reason === 'replacement' ? 'Отозван по замене'
    : Date.parse(device.expiresAt) <= Date.now() ? 'Сессия истекла' : 'Действует';
  return `Подключён ${formatDateTime(device.joinedAt)} · ${state}`;
}

export function DeviceReplacement({ employee, initialDeviceId, onClose, onAccessRefused }: {
  employee: DeviceEmployee; initialDeviceId?: string; onClose: () => void; onAccessRefused?: () => void;
}) {
  const devices = useQuery({
    queryKey: ['work', 'device-replacement', employee.employeeId],
    queryFn: ({ signal }) => listReplacementDevices(employee.employeeId, signal),
    gcTime: 0,
    retry: false,
    refetchInterval: onAccessRefused ? false : 15_000,
  });
  useEffect(() => {
    if (deviceAccessRefused(devices.error)) onAccessRefused?.();
  }, [devices.error, onAccessRefused]);
  const [deviceId, setDeviceId] = useState(initialDeviceId);
  const [origin, setOrigin] = useState(location.origin);
  const [transport, setTransport] = useState<DeviceTransport>(location.protocol === 'http:' ? 'http' : 'https-system');
  const [fingerprint, setFingerprint] = useState('');
  const [attempt, setAttempt] = useState<Attempt>();
  const [pending, setPending] = useState(false);
  const [failure, setFailure] = useState<Failure>();
  const [invitation, setInvitation] = useState<ReplacementInvitation>();
  const [successor, setSuccessor] = useState<string>();
  const [copied, setCopied] = useState(false);
  const data = devices.isError ? undefined : devices.data;
  const selected = data?.find(item => item.deviceId === deviceId);
  const address = deviceServerAddress(origin, transport);
  const link = data && invitation && deviceInvitationLink(invitation);
  const validPin = transport !== 'https-pinned' || isDeviceKeyFingerprint(fingerprint.trim());
  const locked = pending || devices.isFetching || !data;

  const resetConfirmation = () => { setAttempt(undefined); setFailure(undefined); };
  const prepare = () => {
    if (!selected?.canReplace || !address || !validPin) return;
    setAttempt({
      deviceId: selected.deviceId, version: selected.version,
      request: { changeId: newLocalId(), serverUrl: address, transport, keyFingerprint: transport === 'https-pinned' ? fingerprint.trim() : null },
    });
  };
  const issue = async (current: Attempt) => {
    setPending(true);
    setFailure(undefined);
    try {
      setInvitation(await issueReplacementInvitation(current.deviceId, current.version, current.request));
    } catch (error) {
      const status = isAxiosError(error) ? error.response?.status : undefined;
      const accessRefused = deviceAccessRefused(error);
      setFailure({ text: apiError(error, 'Ответ на выпуск не получен.'), uncertain: !accessRefused && (!status || status >= 500) });
      if (accessRefused) onAccessRefused?.();
      if (accessRefused || status === 404) await devices.refetch();
    } finally { setPending(false); }
  };
  const check = async () => {
    const result = await devices.refetch();
    if (result.isError) return;
    const source = result.data?.find(item => item.deviceId === deviceId);
    if (source?.replacedById) {
      setSuccessor(source.replacedById);
      setInvitation(undefined);
      setFailure(undefined);
      return;
    }
    if (invitation && (!source?.canReplace || source.replacementInvitationId !== invitation.invitationId)) {
      setInvitation(undefined);
      resetConfirmation();
      return;
    }
    if (failure?.uncertain && attempt && source?.canReplace) {
      await issue(attempt);
      return;
    }
    if (failure) resetConfirmation();
  };

  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title="Замена допуска устройства"
    busy={pending} footer={<>
      <ModalExit>{link || successor ? 'Закрыть' : 'Отмена'}</ModalExit>
      {attempt && !link && !successor && !failure && <ModalAction onClick={resetConfirmation}>Назад</ModalAction>}
      {(link || failure) && !successor
        ? <ModalPrimary disabled={locked} onClick={() => void check()}>Проверить состояние</ModalPrimary>
        : !successor && (attempt
          ? <ModalPrimary disabled={locked} onClick={() => void issue(attempt)}>Выдать приглашение</ModalPrimary>
          : <ModalPrimary disabled={locked || !selected?.canReplace || !address || !validPin} onClick={prepare}>
            Продолжить замену
          </ModalPrimary>)}
    </>}>
    <div className="space-y-4">
      <p className="text-title-medium">{deviceEmployeeLabel(employee)}</p>
      {devices.isPending && <p role="status" className="text-body-medium">Читаем допуски…</p>}
      {devices.isError && <Banner tone="error">{apiError(devices.error, 'Список допусков получить не удалось.')}{' '}
        <Button variant="text" onClick={() => void check()}>Перечитать</Button>
      </Banner>}
      {data && (successor ? <Banner tone="success">Прежний доступ закрыт. Область отчётов передана допуску {shortId(successor)}.</Banner>
        : link && invitation ? <>
          <Banner tone="success">Приглашение для допуска {shortId(deviceId!)} выдано до {formatDateTime(invitation.expiresAt)}.</Banner>
          <TextField label="Ссылка приглашения" value={link} readOnly />
          {navigator.clipboard && <Button variant="outlined" onClick={() => {
            void navigator.clipboard.writeText(link).then(() => setCopied(true), () => setCopied(false));
          }}>{copied ? 'Ссылка скопирована' : 'Скопировать ссылку'}</Button>}
        </> : attempt ? <>
          <div><h3 className="text-title-medium">Допуск · {shortId(attempt.deviceId)}</h3>
            {selected && <p className="text-body-medium text-on-surface-variant">{deviceDescription(selected)}</p>}
          </div>
          <Banner tone="warning">При подключении нового телефона область отчётов выбранного допуска перейдёт ему. Старый доступ будет закрыт.</Banner>
          {attempt.request.transport === 'http' && <Banner tone="warning">HTTP не шифрует связь. Используйте приглашение только в доверенной сети.</Banner>}
          <p className="text-body-medium">Срок приглашения — 24 часа.</p>
          {failure && <Banner tone={failure.uncertain ? 'warning' : 'error'}>{failure.text}{' '}
            {failure.uncertain ? 'Проверьте состояние, чтобы восстановить результат выпуска.' : 'Перечитайте состояние допуска.'}
          </Banner>}
        </> : <>
          {data.length ? <RadioGroup label="Прежний допуск" value={deviceId} onChange={id => {
            setDeviceId(id);
            setCopied(false);
          }} items={data.map(device => ({
            value: device.deviceId, label: `Допуск · ${shortId(device.deviceId)}`,
            description: device.replacementInvitationExpiresAt
              ? `${deviceDescription(device)} · Есть действующее приглашение` : deviceDescription(device),
            disabled: !device.canReplace,
          }))} /> : <p className="text-body-medium">У сотрудника пока нет зарегистрированных допусков.</p>}
          {selected?.canReplace && <>
            <TextField label="Адрес полевого сервера" value={origin} onChange={event => setOrigin(event.target.value)} />
            <Select label="Защита соединения" value={transport} onValueChange={value => {
              if (value === 'http' || value === 'https-system' || value === 'https-pinned') setTransport(value);
            }}>
              <SelectItem value="https-system">HTTPS · доверенный сертификат</SelectItem>
              <SelectItem value="https-pinned">HTTPS · отпечаток ключа</SelectItem>
              <SelectItem value="http">HTTP · доверенная сеть</SelectItem>
            </Select>
            {transport === 'https-pinned' && <TextField label="SHA-256 отпечаток ключа" value={fingerprint}
              onChange={event => setFingerprint(event.target.value)} />}
          </>}
        </>)}
    </div>
  </Modal>;
}
