import { useState } from 'react';
import { newLocalId } from '@/shared/utils/localId';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { workTypes, type Row, type Site, type Worker } from './sample';

export function AssignmentDialog({ site, worker, row, date, onClose, save }: {
  site: Site; worker: Worker; row?: Row; date: string; onClose: () => void; save: (row: Row) => void;
}) {
  const [work, setWork] = useState('');
  const [section, setSection] = useState('site');
  const [volume, setVolume] = useState(row?.volume?.toString() ?? '');
  const type = workTypes.find(option => option.name === work);
  const unit = row?.unit ?? type?.unit;
  const amount = volume.trim() ? Number(volume.trim().replace(',', '.')) : null;
  const invalid = amount !== null && (!/^\d+([.,]\d{1,4})?$/.test(volume.trim()) || amount <= 0);

  function submit() {
    if (invalid || (!row && !type)) return;
    save(row ? { ...row, volume: amount } : {
      id: newLocalId(), employee: worker.id, work: type!.name, unit: type!.unit, volume: amount,
      section: section === 'site' ? '' : section, source: 'manual', state: 'assigned',
    });
  }

  return <Modal open onOpenChange={open => { if (!open) onClose(); }}
    title={row ? 'Дневной объём' : 'Добавить работу'} nothingToLose
    footer={<><ModalExit /><ModalPrimary disabled={invalid || (!row && !type)} onClick={submit}>
      {row ? 'Сохранить' : 'Добавить'}
    </ModalPrimary></>}>
    <div className="grid gap-4">
      <div className="grid gap-1">
        <p className="text-title-medium">{worker.name}</p>
        <p className="text-body-medium text-on-surface-variant">{site.name} · {date}</p>
      </div>
      {row ? <p className="text-body-large">{row.work}</p> : <>
        <Select label="Вид работы" value={work || undefined} placeholder="Выберите из классификатора" onValueChange={setWork}>
          {workTypes.map(option => <SelectItem key={option.name} value={option.name}>{option.name}</SelectItem>)}
        </Select>
        <Select label="Раздел" value={section} onValueChange={setSection}>
          <SelectItem value="site">По стройке в целом</SelectItem>
          {site.sections.map(option => <SelectItem key={option} value={option}>{option}</SelectItem>)}
        </Select>
      </>}
      <TextField label={unit ? `Дневной объём, ${unit}` : 'Дневной объём'} inputMode="decimal" value={volume}
        onChange={event => setVolume(event.target.value)} hint="Необязательно"
        error={invalid ? 'Укажите положительный объём, до четырёх знаков после запятой' : undefined} />
    </div>
  </Modal>;
}
