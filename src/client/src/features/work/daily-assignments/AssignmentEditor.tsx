import { useState, type ReactNode } from 'react';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { formatDatePrecise } from '@/shared/format/format';
import { useDailyAssignmentWorkTypes, type AssignmentEmployee, type AssignmentRow, type DailyAssignment,
  type WorkTypeChoice } from '@/shared/api/dailyAssignments';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { Banner } from '@/shared/ui/Banner';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { apiError, isConflict } from '@/shared/utils/apiError';
import { newUuid } from '@/shared/utils/localId';

export interface ManualAssignmentDraft {
  id: string;
  workTypeId: string;
  sectionId: string | null;
  plannedVolume: number | null;
}

export function AssignmentEditor({ assignment, employee, row, latest, onClose, create, change, refresh, extra, chooseEmployee }: {
  assignment: DailyAssignment;
  employee?: AssignmentEmployee;
  extra?: boolean;
  chooseEmployee?: ReactNode;
  row?: AssignmentRow;
  latest?: AssignmentRow;
  onClose: () => void;
  create: (draft: ManualAssignmentDraft) => Promise<unknown>;
  change: (base: AssignmentRow, volume: number | null) => Promise<unknown>;
  refresh: () => Promise<unknown>;
}) {
  const [id] = useState(newUuid);
  const [search, setSearch] = useState('');
  const [type, setType] = useState<WorkTypeChoice>();
  const [section, setSection] = useState('site');
  const [text, setText] = useState(() => row?.plannedVolume == null ? '' : String(row.plannedVolume));
  const [pending, setPending] = useState(false);
  const [problem, setProblem] = useState('');
  const [conflict, setConflict] = useState(false);
  const catalog = useDailyAssignmentWorkTypes(assignment.constructionId, useDebouncedValue(search.trim(), 250), !row, extra);
  const choices = catalog.data?.items ?? [];
  const options = type && !choices.some(option => option.id === type.id) ? [type, ...choices] : choices;
  const raw = text.trim();
  const volume = raw ? Number(raw.replace(',', '.')) : null;
  const invalid = volume !== null && (!/^\d+([,.]\d{1,4})?$/.test(raw) || volume <= 0 || volume > 99_999_999_999_999);
  const base = conflict ? latest : row;
  const enabled = !pending && !invalid && (row ? !!base : !!type && !!employee && (employee.assigned || extra) && !conflict);
  const unit = row?.unitName ?? type?.unitName;

  async function submit() {
    if (!enabled) return;
    setPending(true);
    setProblem('');
    try {
      if (base) await change(base, volume);
      else if (type) await create({ id, workTypeId: type.id, sectionId: section === 'site' ? null : section, plannedVolume: volume });
      onClose();
    } catch (error) {
      if (isConflict(error)) {
        await refresh();
        setConflict(true);
      }
      setProblem(apiError(error, 'Не удалось сохранить задание.'));
    } finally {
      setPending(false);
    }
  }

  const fields = <div className="grid gap-4">
      <div>
        {!chooseEmployee && employee && <p className="text-title-medium">{employee.name}</p>}
        <p className="text-body-medium text-on-surface-variant">{assignment.name} · {formatDatePrecise(assignment.date)}</p>
      </div>
      {problem && <Banner tone="error">{problem}
        {conflict && (row && latest ? ' Проверьте обновлённую строку перед сохранением.' : ' Откройте актуальное задание заново.')}
      </Banner>}
      {conflict && row && latest && <p className="text-body-medium">Сейчас в задании: {latest.plannedVolume ?? 'без объёма'} {latest.plannedVolume == null ? '' : latest.unitName}</p>}
      {chooseEmployee}
      {row ? <p className="text-body-large">{row.name}</p> : <>
        <SearchInput ariaLabel="Поиск вида работы" value={search} onChange={setSearch} />
        {catalog.isError ? <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void catalog.refetch() }]}>
          {apiError(catalog.error, 'Не удалось загрузить виды работ.')}
        </Banner> : <Select label="Вид работы" value={type?.id} placeholder="Выберите из классификатора"
          disabled={catalog.isPending || !options.length} onValueChange={value => setType(options.find(option => option.id === value))}>
          {options.map(option => <SelectItem key={option.id} value={option.id}>{option.name}</SelectItem>)}
        </Select>}
        {catalog.isPending && <p role="status" className="text-body-medium">Загружаем виды работ…</p>}
        {catalog.data?.reason && <p role="status" className="text-body-medium">{catalog.data.reason}</p>}
        {catalog.data?.more && <p className="text-body-small">Уточните поиск, чтобы увидеть другие виды работ.</p>}
        {catalog.data && !catalog.data.reason && !options.length && <p role="status" className="text-body-medium">Виды работ не найдены.</p>}
        <Select label="Раздел" value={section} onValueChange={setSection}>
          <SelectItem value="site">По стройке в целом</SelectItem>
          {assignment.sections?.map(option => <SelectItem key={option.id} value={option.id}>{option.name}</SelectItem>)}
        </Select>
      </>}
      <TextField label={unit ? `Дневной объём, ${unit}` : 'Дневной объём'} inputMode="decimal" value={text}
        onChange={event => setText(event.target.value)} disabled={pending} hint="Необязательно"
        error={invalid ? 'Укажите положительный объём в пределах 99 999 999 999 999, до четырёх знаков после запятой' : undefined} />
    </div>;
  if (extra) return <Card variant="filled" title={row ? 'Уточнить дневной объём' : 'Выдать дополнительное задание'}
    actions={<><Button variant="text" disabled={pending} onClick={onClose}>Отмена</Button>
      <Button disabled={!enabled} loading={pending} onClick={() => void submit()}>{row ? 'Сохранить' : 'Выдать задание'}</Button></>}>
    {fields}
  </Card>;
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={row ? 'Дневной объём' : 'Добавить работу'}
    isDirty={row ? text !== (row.plannedVolume == null ? '' : String(row.plannedVolume)) : !!(raw || type || section !== 'site')}
    busy={pending}
    footer={<><ModalExit disabled={pending} /><ModalPrimary disabled={!enabled} loading={pending} onClick={() => void submit()}>
      {row ? 'Сохранить' : 'Добавить'}
    </ModalPrimary></>}>{fields}</Modal>;
}
