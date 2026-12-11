import { useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import {
  assignmentReportContextKey, saveAssignmentReport, useAssignmentMaterials, useAssignmentReportContext,
  type AssignmentRow, type DailyAssignment,
} from '@/shared/api/dailyAssignments';
import { ownReportsKey, submitWorkReport, type ReportInput, type ReportShift } from '@/shared/api/workReports';
import { formatDatePrecise } from '@/shared/format/format';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { SearchInput } from '@/shared/ui/SearchInput';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { apiError, isConflict } from '@/shared/utils/apiError';
import { newUuid } from '@/shared/utils/localId';
import { contentsOf, emptyLine, reportInput, sameContent } from '../entry/reportContents';

export function AssignmentFact({ site, row, unavailable, close }: {
  site: DailyAssignment; row: AssignmentRow; unavailable: boolean; close: () => void;
}) {
  const [shift, setShift] = useState<ReportShift>('day');
  const [keys] = useState(() => ({ day: { id: newUuid(), lineId: newUuid() }, night: { id: newUuid(), lineId: newUuid() } }));
  const { id, lineId } = keys[shift];
  const retry = useRef<{ key: string; change: string } | null>(null);
  const creations = useRef<Partial<Record<ReportShift, { input: ReportInput; change: string }>>>({});
  const [materialSearch, setMaterialSearch] = useState('');
  const [draft, setDraft] = useState<{
    volume?: string; hours?: string; location?: string; variantId?: string; materialId?: string;
  }>({});
  const [failed, setFailed] = useState('');
  const [conflict, setConflict] = useState(false);
  const [busy, setBusy] = useState(false);
  const [saved, setSaved] = useState('');
  const query = useAssignmentReportContext(site.constructionId, site.date, shift, !unavailable);
  const report = query.data?.report;
  const kind = query.data?.kinds.find(item => item.id === row.workTypeId);
  const materials = useAssignmentMaterials(site.constructionId, site.date, row.id ?? '',
    useDebouncedValue(materialSearch.trim(), 250), !unavailable && !!row.id && kind?.requiresMaterials === true);
  const lines = report?.lines ?? [];
  const existing = lines.find(line => line.dailyAssignmentId === row.id);
  const base = contentsOf(report ?? undefined);
  const hours = draft.hours ?? base.hours;
  const volume = draft.volume ?? base.lines.find(line => line.id === existing?.id)?.volume ?? '';
  const location = draft.location ?? existing?.location ?? '';
  const variantId = draft.variantId ?? existing?.variantId ?? undefined;
  const choices = materials.data?.items ?? [];
  const editable = !unavailable && query.data && !query.data.periodClosed
    && (!report || report.status === 'draft' || report.status === 'returned');
  const hasDraft = Object.keys(draft).length > 0;
  const qc = useQueryClient();
  const navigate = useNavigate();
  const refresh = async () => {
    await Promise.all([query.refetch(), qc.invalidateQueries({ queryKey: ownReportsKey })]);
  };

  async function save(submit = false) {
    setFailed('');
    setBusy(true);
    try {
      if (submit && report) await submitWorkReport('own', report, newUuid());
      else {
        const previous = base.lines.find(line => line.id === existing?.id);
        const fact = { ...(previous ?? { ...emptyLine(), id: lineId, workTypeId: row.workTypeId,
          sectionId: row.sectionId ?? null, unitId: row.unitId }), volume, location, variantId: variantId ?? null,
          materials: draft.materialId && !previous?.materials.some(item => item.nomenclatureId === draft.materialId)
            ? [...previous?.materials ?? [], { nomenclatureId: draft.materialId, note: null }] : previous?.materials ?? [] };
        const revised = previous ? base.lines.map(line => line.id === previous.id ? fact : line) : [...base.lines, fact];
        const body = reportInput({ constructionId: site.constructionId, date: site.date, shift },
          { hours, lines: revised }, report?.note ?? null, base);
        const input = { ...body, lines: body.lines.map(line => line.id === fact.id
          ? { ...line, dailyAssignmentId: row.id } : line) };
        const reportId = report?.id ?? id;
        const version = report?.version ?? '0';
        const key = JSON.stringify([reportId, version, input]);
        // Потерянный ответ проверяем повтором исходного создания. Более поздний ввод остаётся черновиком.
        const creation = report ? undefined : (creations.current[shift] ??= { input, change: newUuid() });
        const attempt = creation ?? (retry.current?.key === key ? retry.current : (retry.current = { key, change: newUuid() }));
        const written = await saveAssignmentReport(reportId, version, creation?.input ?? input, attempt.change);
        delete creations.current[shift];
        const contextKey = assignmentReportContextKey(site.constructionId, site.date, shift);
        await qc.cancelQueries({ queryKey: contextKey });
        qc.setQueryData<typeof query.data>(contextKey, context => context && { ...context, report: written });
        if (creation && !sameContent(creation.input, input)) {
          await refresh();
          setSaved('Первое сохранение подтверждено. Сохраните изменения ещё раз.');
          return;
        }
      }
      await refresh();
      setDraft({});
      setSaved(submit ? 'Отчёт подан на приёмку.' : 'Отчёт сохранён.');
    } catch (error) {
      const status = (error as { response?: { status?: number } })?.response?.status;
      if (!report && status && status >= 400 && status < 500 && status !== 408) delete creations.current[shift];
      setConflict(isConflict(error));
      setFailed(apiError(error, 'Не удалось сохранить факт из задания.'));
    } finally {
      setBusy(false);
    }
  }

  return <Card variant="filled" title={row.name}>
    <div className="grid gap-3">
      <p>{site.name} · {formatDatePrecise(site.date)} · {row.sectionId ? row.sectionName ?? 'Раздел недоступен' : 'По стройке в целом'}</p>
      <Select label="Смена" value={shift} disabled={busy || unavailable} onValueChange={value => {
        setShift(value as ReportShift); setDraft({}); setSaved(''); setFailed(''); setConflict(false);
      }}>
        <SelectItem value="day">Дневная</SelectItem><SelectItem value="night">Ночная</SelectItem>
      </Select>
      {unavailable && <Banner tone="info">Задание больше недоступно для переноса.</Banner>}
      {!unavailable && query.isPending && <p role="status">Загружаем отчёт…</p>}
      {!unavailable && query.isError && <Banner tone="error" actions={[{ label: 'Перечитать отчёт', onClick: () => void query.refetch() }]}>
        {apiError(query.error, 'Не удалось загрузить отчёт.')}
      </Banner>}
      {query.data?.restricted && <p>Разовый доступ · доступны ваши выданные работы на эту дату.</p>}
      {failed && <Banner tone="error" actions={conflict && !unavailable ? [{ label: 'Перечитать отчёт', onClick: () => {
        void query.refetch().then(result => { if (result.isSuccess) { setConflict(false); setFailed(''); } });
      } }] : undefined}>{failed} Введённые данные сохранены в карточке.</Banner>}
      {saved && <Banner tone="info">{saved}</Banner>}
      {query.data?.periodClosed && <Banner tone="info">Период закрыт.</Banner>}
      {!unavailable && query.data && !query.data.periodClosed && !editable && <Banner tone="info">{report?.status === 'accepted' ? 'Отчёт принят.' : 'Отчёт уже подан.'}</Banner>}
      {(editable || hasDraft) && <>
        <TextField label={row.unitName ? 'Факт, ' + row.unitName : 'Фактический объём'} inputMode="decimal" value={volume}
          onChange={event => { setSaved(''); setDraft({ ...draft, volume: event.target.value }); }} disabled={busy} readOnly={!editable} />
        <TextField label="Часы за смену" inputMode="decimal" value={hours}
          onChange={event => { setSaved(''); setDraft({ ...draft, hours: event.target.value }); }} disabled={busy} readOnly={!editable} />
        {!!kind?.variants.length && <Select label="Вариант вида работы" value={variantId} disabled={busy || !editable}
          onValueChange={value => setDraft({ ...draft, variantId: value })}>
          {kind.variants.map(item => <SelectItem key={item.id} value={item.id}>{item.name}</SelectItem>)}
        </Select>}
        <TextField label="Место" required={kind?.requiresLocation} value={location} onChange={event => {
          setSaved(''); setDraft({ ...draft, location: event.target.value });
        }} disabled={busy} readOnly={!editable} />
        {kind?.requiresMaterials && <>
          {editable && <SearchInput ariaLabel="Поиск материала" value={materialSearch} onChange={setMaterialSearch} />}
          <Select label="Добавить материал" value={draft.materialId} disabled={busy || !editable || choices.length === 0}
            onValueChange={materialId => setDraft({ ...draft, materialId })}>
            {choices.map(item => <SelectItem key={item.id} value={item.id}>{item.name}</SelectItem>)}
          </Select>
          {editable && materials.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void materials.refetch() }]}>
            {apiError(materials.error, 'Не удалось загрузить материалы.')}
          </Banner>}
        </>}
      </>}
      <div className="flex flex-wrap gap-2">
        {editable && <Button disabled={busy || conflict || !(Number(volume.replace(',', '.')) > 0) || !hours.trim() || (!!kind?.variants.length && !variantId)}
          onClick={() => void save()}>Сохранить факт</Button>}
        {editable && report && !hasDraft && <Button variant="tonal" disabled={busy || conflict}
          onClick={() => void save(true)}>Подать отчёт</Button>}
        {report && <Button variant="text" disabled={busy} onClick={() => navigate('/my-reports/' + report.id)}>Весь отчёт</Button>}
        <Button variant="text" disabled={busy} onClick={close}>Свернуть</Button>
      </div>
    </div>
  </Card>;
}
