import { useState, type ReactNode } from 'react';
import { useMutation } from '@tanstack/react-query';
import { isAxiosError } from 'axios';
import { useProductName } from '@/shared/api/branding';
import {
  deviceAccessRefused, deviceEmployeeLabel, deviceInvitationLink, deviceReasonLabel, deviceServerAddress,
  isDeviceKeyFingerprint, issueDeviceInvitation, type DeviceEmployee,
  revokeDevice, type DeviceDeskResponse, type DeviceRevocationReason, type DeviceTransport, type OfficeDevice,
} from '@/shared/api/workDeviceReplacement';
import { formatDateTime, formatNumber } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { apiError } from '@/shared/utils/apiError';

export function DeviceInviteDialog({ employee, onClose, onAccessRefused }: {
  employee: DeviceEmployee; onClose: () => void; onAccessRefused?: () => void;
}) {
  const productName = useProductName();
  const [transport, setTransport] = useState<DeviceTransport>('https-system');
  const [server, setServer] = useState(() => `https://${location.host}`);
  const [pin, setPin] = useState('');
  const [acceptedHttp, setAcceptedHttp] = useState(false);
  const [copied, setCopied] = useState(false);
  const [copyFailed, setCopyFailed] = useState(false);
  const invitation = useMutation({
    mutationFn: issueDeviceInvitation.bind(null, employee.employeeId),
    gcTime: 0,
    onError: error => { if (deviceAccessRefused(error)) onAccessRefused?.(); },
  });
  const address = deviceServerAddress(server, transport);
  const http = transport === 'http';
  const pinned = transport === 'https-pinned';
  const valid = !!address && (!http || acceptedHttp) && (!pinned || isDeviceKeyFingerprint(pin.trim()));
  const link = invitation.data && deviceInvitationLink(invitation.data);

  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title="Пригласить устройство"
    busy={invitation.isPending} footer={<>
      <ModalExit>{link ? 'Закрыть' : 'Отмена'}</ModalExit>
      {!link && <ModalPrimary disabled={!valid || invitation.isPending} onClick={() => {
        if (address && valid)
          invitation.mutate({ serverUrl: address, transport, keyFingerprint: pinned ? pin.trim() : null });
      }}>Выдать приглашение</ModalPrimary>}
    </>}>
    <div className="space-y-4">
      <div>
        <p className="text-title-medium">{deviceEmployeeLabel(employee)}</p>
        {productName && <p className="text-body-medium">Приложение «{productName}»</p>}
      </div>
      {link && invitation.data ? <>
        <Banner tone="success">Одноразовое приглашение действует до {formatDateTime(invitation.data.expiresAt)}.</Banner>
        <TextField label="Ссылка приглашения" value={link} readOnly />
        {navigator.clipboard && <Button variant="outlined" onClick={async () => {
          try { await navigator.clipboard.writeText(link); setCopied(true); setCopyFailed(false); }
          catch { setCopyFailed(true); }
        }}>{copied ? 'Ссылка скопирована' : 'Скопировать ссылку'}</Button>}
        {copyFailed && <Banner tone="error">Скопируйте ссылку из поля приглашения.</Banner>}
      </> : <>
        <Select label="Защита соединения" value={transport} disabled={invitation.isPending} onValueChange={value => {
          if (value !== 'http' && value !== 'https-pinned' && value !== 'https-system') return;
          setTransport(value);
          setAcceptedHttp(false);
          setServer(server.replace(/^https?:\/\//, value === 'http' ? 'http://' : 'https://'));
        }}>
          <SelectItem value="https-system">HTTPS · доверенный сертификат</SelectItem>
          <SelectItem value="https-pinned">HTTPS · отпечаток ключа</SelectItem>
          <SelectItem value="http">HTTP · доверенная сеть</SelectItem>
        </Select>
        <TextField label="Адрес полевого сервера" value={server} disabled={invitation.isPending}
          onChange={event => { setServer(event.target.value); setAcceptedHttp(false); }} />
        {pinned && <TextField label="SHA-256 отпечаток ключа" value={pin} disabled={invitation.isPending}
          onChange={event => setPin(event.target.value)} />}
        {http && <>
          <Banner tone="warning">HTTP передаёт токен и содержимое отчётов открытым текстом. Используйте только в доверенной сети.</Banner>
          <Checkbox checked={acceptedHttp} onChange={setAcceptedHttp} label="Подтверждаю использование HTTP"
            disabled={invitation.isPending} />
        </>}
        {invitation.isError && <Banner tone="error">{apiError(invitation.error, 'Приглашение получить не удалось.')}</Banner>}
      </>}
    </div>
  </Modal>;
}

export function DeviceRevokeDialog({ device, desk, liveDevice, onClose, onChanged, onAccessRefused, children }: {
  device: OfficeDevice;
  desk: DeviceDeskResponse;
  liveDevice?: OfficeDevice;
  onClose: () => void;
  onChanged: () => void;
  onAccessRefused?: () => void;
  children: ReactNode;
}) {
  const [chosenReason, setChosenReason] = useState<DeviceRevocationReason>();
  const stoppingDelivery = device.revokedAt !== null;
  const reason = stoppingDelivery ? 'lost' : chosenReason;
  const revoke = useMutation({
    mutationFn: (selected: DeviceRevocationReason) => revokeDevice(device.deviceId, device.version, selected),
    onSuccess: onChanged,
    onError: error => { if (deviceAccessRefused(error)) onAccessRefused?.(); },
  });
  const conflict = liveDevice?.version !== device.version
    || liveDevice.observation?.receivedAt !== device.observation?.receivedAt
    || (isAxiosError(revoke.error) && [404, 409].includes(revoke.error.response?.status ?? 0));
  const delivery = desk.deliveryDays > 0
    ? `Досылка в течение ${formatNumber(desk.deliveryDays)} дн. для своих отчётов за даты по день отзыва включительно.`
    : 'Срок досылки в настройках равен нулю. Доступ закрывается сразу.';
  const lost = { value: 'lost', label: deviceReasonLabel.lost, description: 'Доступ закрывается сразу. Досылка прекращается.' } as const;
  const items = [
    { value: 'replacement', label: deviceReasonLabel.replacement, description: delivery },
    { value: 'dismissal', label: deviceReasonLabel.dismissal, description: `${delivery} Передача допуска недоступна.` },
    lost,
  ] satisfies { value: DeviceRevocationReason; label: string; description: string }[];
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title="Отозвать устройство"
    busy={revoke.isPending} footer={<>
      <ModalExit />
      {conflict ? <ModalPrimary onClick={onChanged}>Перечитать устройство</ModalPrimary>
        : <ModalPrimary disabled={!reason || revoke.isPending} onClick={() => { if (reason) revoke.mutate(reason); }}>
          Подтвердить отзыв
        </ModalPrimary>}
    </>}>
    <div className="space-y-4">
      {children}
      {conflict && <Banner tone="warning">Сведения изменились. Перечитайте устройство и заново откройте отзыв.</Banner>}
      {revoke.isError && !conflict && <Banner tone="error">{apiError(revoke.error, 'Устройство не отозвано.')}</Banner>}
      {stoppingDelivery ? <>
        <p className="text-body-medium">Причина отзыва — {lost.label}</p>
        <Banner tone="warning">{lost.description}</Banner>
      </> : <RadioGroup label="Причина отзыва" items={items} value={chosenReason} onChange={setChosenReason}
        disabled={conflict || revoke.isPending} />}
    </div>
  </Modal>;
}
