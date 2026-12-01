import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';

const reasons = [
  { value: 'replacement', label: 'Замена телефона', description: 'Досылка до 14 дней для отчётов за даты по день отзыва включительно.' },
  { value: 'dismissal', label: 'Увольнение', description: 'Досылка до 14 дней для отчётов за даты по день отзыва включительно. Передача допуска на новый телефон недоступна.' },
  { value: 'lost', label: 'Телефон утерян', description: 'Доступ закрывается сразу. Досылка с этого телефона прекращается.' },
];

export function RevokeDialog({ details, stale, onClose, onRevoke }: {
  details: React.ReactNode;
  stale: boolean;
  onClose: () => void;
  onRevoke: (reasonLabel: string) => void;
}) {
  const [reason, setReason] = useState<string>();
  const [conflict, setConflict] = useState(false);
  const [checked, setChecked] = useState(false);
  const selected = reasons.find(item => item.value === reason);
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title="Отозвать устройство" footer={<>
    <ModalExit />
    <ModalPrimary disabled={!reason && !conflict} onClick={() => {
      if (conflict) { setConflict(false); setChecked(true); setReason(undefined); }
      else if (stale && !checked) setConflict(true);
      else if (selected) onRevoke(selected.label);
    }}>{conflict ? 'Перечитать устройство' : 'Подтвердить отзыв'}</ModalPrimary>
  </>}>
    <div className="space-y-4">
      {details}
      {conflict && <Banner tone="error">Допуск изменился. Перечитайте сведения и заново выберите причину.</Banner>}
      {checked && <Banner tone="info">Сведения обновлены. Сверьте их перед отзывом.</Banner>}
      <RadioGroup label="Причина отзыва" items={reasons} value={reason} onChange={setReason} disabled={conflict} />
      <p className="text-body-small text-on-surface-variant">Срок досылки в этом примере задан настройками экземпляра.</p>
    </div>
  </Modal>;
}

export function InviteDialog({ name, onClose, onIssue }: { name: string; onClose: () => void; onIssue: () => void }) {
  const [transport, setTransport] = useState('https-system');
  const [host, setHost] = useState('field.example.invalid');
  const [fingerprint, setFingerprint] = useState('');
  const [httpAccepted, setHttpAccepted] = useState(false);
  const [issued, setIssued] = useState(false);
  const [copied, setCopied] = useState(false);
  const http = transport === 'http';
  const pinned = transport === 'https-pinned';
  const address = `${http ? 'http' : 'https'}://${host.trim()}`;
  const link = `${address}/m/join#demo-invitation`;
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title="Пригласить устройство" footer={<>
    <ModalExit>{issued ? 'Закрыть' : 'Отмена'}</ModalExit>
    {!issued && <ModalPrimary disabled={!host.trim() || (pinned && !fingerprint.trim()) || (http && !httpAccepted)}
      onClick={() => { setIssued(true); onIssue(); }}>Выдать приглашение</ModalPrimary>}
  </>}>
    <div className="space-y-4">
      <div><p className="text-title-medium">{name}</p><p className="text-body-medium">Приложение «BHS.CRG · Полевой ввод»</p></div>
      {issued ? <>
        <Banner tone="success">Одноразовая ссылка выдана на 24 часа.</Banner>
        <TextField label="Ссылка приглашения" value={link} readOnly />
        <Button variant="outlined" onClick={async () => {
          try { await navigator.clipboard.writeText(link); setCopied(true); } catch { setCopied(false); }
        }}>{copied ? 'Ссылка скопирована' : 'Скопировать ссылку'}</Button>
      </> : <>
        <Select label="Защита соединения" value={transport} onValueChange={value => {
          setTransport(value); setHttpAccepted(false);
        }}>
          <SelectItem value="https-system">HTTPS · доверенный сертификат</SelectItem>
          <SelectItem value="https-pinned">HTTPS · отпечаток ключа</SelectItem>
          <SelectItem value="http">HTTP · доверенная сеть</SelectItem>
        </Select>
        <TextField label="Хост полевого сервера" value={host} onChange={event => setHost(event.target.value)} />
        {pinned && <TextField label="SHA-256 отпечаток ключа" value={fingerprint}
          onChange={event => setFingerprint(event.target.value)} />}
        {http && <>
          <Banner tone="warning">HTTP передаёт токен и содержимое отчётов открытым текстом. Используйте только в доверенной сети.</Banner>
          <Button variant={httpAccepted ? 'tonal' : 'outlined'} aria-pressed={httpAccepted}
            onClick={() => setHttpAccepted(!httpAccepted)}>Подтверждаю использование HTTP</Button>
        </>}
      </>}
    </div>
  </Modal>;
}
