import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { EmptyState } from '@/shared/ui/EmptyState';
import { Icon } from '@/shared/ui/Icon';
import { LinkIcon } from '@/shared/ui/icons';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { RowActionsMenu } from '@/shared/ui/RowActionsMenu';
import { StatusText } from '@/shared/ui/StatusText';
import { TextField } from '@/shared/ui/TextField';
import { InviteDialog, RevokeDialog } from '../mob10/DeviceDialogs';
import { closeReason, type Device, type Person, type Scenario } from './examples';

type Invitation = { id: string; replaces?: string };
type Action = { kind: 'invite' } | { kind: 'replace' | 'revoke'; device: Device };

function DeviceDetails({ device }: { device: Device }) {
  const known = device.observation !== 'unknown';
  const old = device.observation === 'old';
  return <div className="space-y-3">
    <div>
      <h3 className="text-title-medium">Устройство · {device.id}</h3>
      <StatusText tone={device.closed || device.successor ? 'neutral' : 'success'}>
        {device.successor ? `Допуск передан устройству ${device.successor}`
          : device.closed ? `Отозвано · ${closeReason[device.closed]}` : 'Допуск действует'}
      </StatusText>
    </div>
    {old && <Banner tone="warning">Сведения об очереди устарели</Banner>}
    <dl className="grid gap-3 text-body-small min-[560px]:grid-cols-2">
      <div>
        <dt className="text-on-surface-variant">В очереди</dt>
        <dd>{!known ? 'Неизвестно' : old ? '2 отчёта · старейший от 2 декабря' : '0 · подтверждено устройством'}</dd>
      </div>
      <div>
        <dt className="text-on-surface-variant">Последний контакт</dt>
        <dd>{!known ? 'Не зарегистрирован' : old ? '4 декабря, 16:42' : '6 декабря, 10:31'}</dd>
      </div>
      <div>
        <dt className="text-on-surface-variant">Замер на телефоне</dt>
        <dd>{!known ? 'Замеров ещё нет' : old ? '4 декабря, 16:41' : '6 декабря, 10:31'}</dd>
      </div>
      <div>
        <dt className="text-on-surface-variant">Сборка приложения · версия записи</dt>
        <dd>{known ? '2143026' : 'Не получена'} · {device.closed || device.successor ? '19' : '18'}</dd>
      </div>
    </dl>
  </div>;
}

function ReplacementDialog({ person, device, nextId, onIssue, onClose }: {
  person: Person; device: Device; nextId: string; onIssue: () => void; onClose: () => void;
}) {
  const [issued, setIssued] = useState(false);
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title="Заменить допуск"
    footer={<><ModalExit>{issued ? 'Закрыть' : 'Отмена'}</ModalExit>
      {!issued && <ModalPrimary onClick={() => { onIssue(); setIssued(true); }}>Выдать приглашение на замену</ModalPrimary>}
    </>}>
    <div className="space-y-4">
      <p className="text-title-medium">{person.name} · таб. № {person.number}</p>
      <DeviceDetails device={device} />
      {issued ? <>
        <Banner tone="success">Ссылка на замену действует 24 часа.</Banner>
        <TextField label="Ссылка на замену" value={`https://field.example.invalid/m/join#demo-replace-${nextId}`} readOnly />
      </> : <Banner tone="info">Когда новый телефон подключится, он получит область отчётов устройства {device.id}.
        Прежний допуск закроется. Остальные устройства сотрудника продолжат работать.</Banner>}
    </div>
  </Modal>;
}

function revocationReason(label: string): NonNullable<Device['closed']> {
  if (label === 'Телефон утерян') return 'lost';
  return label === 'Увольнение' ? 'dismissed' : 'retired';
}

export function DeviceWorkspace({ person, devices, scenario, allowed, onChange, onClose }: {
  person: Person; devices: Device[]; scenario: Scenario; allowed: boolean;
  onChange: (devices: Device[]) => void; onClose?: () => void;
}) {
  const [action, setAction] = useState<Action>();
  const [invitation, setInvitation] = useState<Invitation>();
  const [refreshed, setRefreshed] = useState(false);
  const closeAction = () => setAction(undefined);
  const nextId = `N${person.number}-${devices.length + 1}`;
  if (!allowed || (scenario === 'access-lost' && refreshed)) return <div className="space-y-3">
    <Banner tone="warning">Управление недоступно. У сотрудника нет действующего назначения на вашей стройке.</Banner>
    {onClose && <Button variant="text" onClick={onClose}>Закрыть устройства</Button>}
  </div>;
  if (!refreshed && scenario === 'loading') return <div className="space-y-3">
    <p role="status" className="text-body-medium">Читаем устройства…</p>
    <Button variant="outlined" onClick={() => setRefreshed(true)}>Получить ответ для макета</Button>
  </div>;
  if (!refreshed && scenario === 'failure') return <div className="space-y-3">
    <Banner tone="error">Устройства получить не удалось.</Banner>
    <Button variant="outlined" onClick={() => setRefreshed(true)}>Перечитать</Button>
  </div>;

  const connect = () => {
    if (!invitation) return;
    onChange([{ id: invitation.id, observation: 'unknown' }, ...devices.map(device =>
      device.id === invitation.replaces ? { ...device, successor: invitation.id } : device)]);
    setInvitation(undefined);
  };

  return <div className="space-y-4">
    <div className="flex flex-wrap items-center gap-2">
      {!person.archived && <Button variant="filled" onClick={() => setAction({ kind: 'invite' })}>Пригласить устройство</Button>}
      <Button variant="text" onClick={() => setRefreshed(true)}>Обновить устройства</Button>
      {onClose && <Button variant="text" onClick={onClose}>Закрыть устройства</Button>}
    </div>
    {person.archived && <Banner tone="info">Сотрудник в архиве. Доступна история устройств.</Banner>}
    {invitation && <Card variant="filled" className="space-y-3">
      <p className="text-body-medium">{invitation.replaces ? `Приглашение на замену устройства ${invitation.replaces} выдано.`
        : 'Приглашение выдано. Устройство пока не подключилось.'} Срок действия — 24 часа.</p>
      <Button variant="tonal" onClick={connect}>Смоделировать подключение</Button>
    </Card>}
    {devices.length === 0 && <EmptyState icon={<Icon icon={LinkIcon} size={40} aria-hidden />}
      title="У сотрудника пока нет устройств" />}
    {devices.map(device => {
      const canRevoke = !device.successor && !device.closed;
      const canReplace = !person.archived && !device.successor && device.closed !== 'dismissed';
      return <Card variant="filled" className="relative space-y-3" key={device.id}>
        <div className={canRevoke || canReplace ? 'pr-8' : undefined}><DeviceDetails device={device} /></div>
        {(canRevoke || canReplace) && <div className="absolute right-2 top-1">
          <RowActionsMenu ariaLabel={`Действия устройства ${device.id}`} actions={[
            ...(canReplace ? [{ key: 'replace', label: 'Заменить допуск', onSelect: () => setAction({ kind: 'replace', device }) }] : []),
            ...(canRevoke ? [{ key: 'revoke', label: 'Отозвать устройство', danger: true, onSelect: () => setAction({ kind: 'revoke', device }) }] : []),
          ]} />
        </div>}
      </Card>;
    })}
    {action?.kind === 'invite' && <InviteDialog name={`${person.name} · таб. № ${person.number}`}
      onClose={closeAction} onIssue={() => setInvitation({ id: nextId })} />}
    {action?.kind === 'replace' && <ReplacementDialog person={person} device={action.device} nextId={nextId}
      onClose={closeAction} onIssue={() => setInvitation({ id: nextId, replaces: action.device.id })} />}
    {action?.kind === 'revoke' && <RevokeDialog stale={scenario === 'conflict'} details={<DeviceDetails device={action.device} />}
      onClose={closeAction} onRevoke={label => {
        onChange(devices.map(device => device.id === action.device.id ? { ...device, closed: revocationReason(label) } : device));
        closeAction();
      }} />}
  </div>;
}
