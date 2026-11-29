import { useRef, useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { bindUnlistedReport, useUnlistedPreview, type BindingInput, type HoursSource,
  type useUnlistedDetail } from '@/shared/api/workUnlisted';
import { formatDate, formatDayTime } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { ModalBanner } from '@/shared/ui/ModalBanner';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { Select, SelectItem } from '@/shared/ui/Select';
import { apiError } from '@/shared/utils/apiError';
import { newUuid } from '@/shared/utils/localId';
import { BindingReportPane } from './BindingReportPane';
import { UnlistedLineMapping } from './UnlistedLineMapping';
import { bindingChoices, bindingHours, hasUnmappedInputs, type LineChoices } from './unlistedBindingForm';

type Detail = NonNullable<ReturnType<typeof useUnlistedDetail>['data']>;
const EMPTY_SECTION = 'without-section';

export function UnlistedBindingDialog({ detail, close, done }: {
  detail: Detail; close: () => void; done: (id: string) => void;
}) {
  const [site, setSite] = useState('');
  const pending = useUnlistedPreview(detail.header.id, site);
  const [hoursFrom, setHours] = useState<HoursSource>();
  const [sections, setSections] = useState<Record<string, string>>({});
  const [choices, setChoices] = useState<Record<string, LineChoices>>({});
  const retry = useRef<{ key: string; id: string } | undefined>(undefined);
  const { header } = detail;
  const preview = pending.isSuccess && !pending.isFetching ? pending.data : undefined;
  const bind = useMutation({ mutationFn: ({ version, input, changeId }: { version: string; input: BindingInput; changeId: string }) =>
    bindUnlistedReport(header.id, version, input, changeId), onSuccess: result => done(result.id) });
  const stale = (bind.error as { response?: { status?: number } } | null)?.response?.status === 409;
  const needsMapping = preview && hasUnmappedInputs(preview.source.lines, choices);
  const missingSection = preview?.source.lines.some(line => line.sectionId && !preview.site.sections.some(s => s.id === line.sectionId)
    && !Object.hasOwn(sections, line.id));
  const confirmable = preview && !preview.periodClosed && !preview.hiddenDraft && !needsMapping && !missingSection
    && (!preview.hoursDiffer || !!hoursFrom);
  const isDirty = hoursFrom !== undefined || Object.keys(sections).length > 0 || Object.keys(choices).length > 0;

  function resetChoice() {
    setHours(undefined);
    setSections({});
    setChoices({});
    bind.reset();
    retry.current = undefined;
  }

  function confirm() {
    if (!preview || !confirmable || bind.isPending) return;
    const input: BindingInput = {
      constructionId: site, targetId: preview.target?.id ?? null, targetVersion: preview.target?.version ?? null, hoursFrom,
      sections: Object.entries(sections).map(([lineId, section]) => ({ lineId, sectionId: section === EMPTY_SECTION ? null : section })),
      ...bindingChoices(choices),
    };
    const key = JSON.stringify([preview.source.version, input]);
    if (retry.current?.key !== key) retry.current = { key, id: newUuid() };
    bind.mutate({ input, changeId: retry.current.id, version: preview.source.version });
  }

  return <Modal open wide busy={bind.isPending} isDirty={isDirty} title="Привязать отчёт" onOpenChange={open => { if (!open) close(); }}
    footer={<><ModalExit>Отмена</ModalExit><ModalPrimary disabled={!stale && !confirmable} loading={bind.isPending}
      onClick={stale ? () => { resetChoice(); void pending.refetch(); } : confirm}>
      {stale ? 'Обновить предпросмотр' : 'Подтвердить привязку'}</ModalPrimary></>}>
    <div className="space-y-4">
      <p className="text-body-medium">{header.employeeName ?? 'Сотрудник'} · {formatDate(header.date)} · {header.shift === 'night' ? 'ночная смена' : 'дневная смена'}</p>
      <Select label="Целевая стройка" value={site} disabled={bind.isPending} onValueChange={value => { resetChoice(); setSite(value); }}>
        {detail.targets.map(target => <SelectItem key={target.id} value={target.id}>{target.name}</SelectItem>)}
      </Select>
      {bind.isError && <ModalBanner tone="error">{apiError(bind.error, 'Не удалось привязать отчёт.')}</ModalBanner>}
      {site && pending.isFetching && <p role="status" className="text-body-medium">Загрузка предпросмотра…</p>}
      {pending.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void pending.refetch() }]}>
        {apiError(pending.error, 'Не удалось получить предпросмотр.')}
      </Banner>}
      {preview && <>
      {preview.periodClosed && <Banner tone="error">Период закрыт. Привязка недоступна.</Banner>}
      {preview.hiddenDraft && <Banner tone="warning">Совпал черновик. {preview.autoSubmitAt &&
        `Автоподача ${formatDayTime(preview.autoSubmitAt, preview.site.timeZoneId)}. `}Привязка станет доступна после подачи.</Banner>}
      {preview.needsReacceptance && <Banner tone="warning">Совпавший отчёт уже принят. После объединения он снова будет ждать приёмки.</Banner>}
      {preview.hoursDiffer && <Banner tone="warning">Неполный: проверьте часы. Оба исходных значения и ваш выбор сохранятся в журнале.</Banner>}
      {needsMapping && <Banner tone="warning">Для переноса некоторых строк нужно сопоставить виды работ или материалы.</Banner>}
      <div className="grid gap-4 sm:grid-cols-2">
        <BindingReportPane title={header.unlistedSiteName} report={preview.source} labels={preview.labels} lineAction={(line, index) => <>
          <UnlistedLineMapping line={line} position={index + 1} scope={{ siteId: site, date: header.date, mode: 'entry' }}
            value={choices[line.id]} disabled={bind.isPending || preview.periodClosed || preview.hiddenDraft}
            onChange={value => setChoices(previous => ({ ...previous, [line.id]: value }))} />
          {(preview.site.sections.length > 0 || !!line.sectionId) && <Select label={`Раздел для строки ${index + 1}`}
            value={sections[line.id] ?? (preview.site.sections.some(s => s.id === line.sectionId) ? line.sectionId! : line.sectionId ? '' : EMPTY_SECTION)}
            onValueChange={value => setSections(previous => ({ ...previous, [line.id]: value }))} disabled={bind.isPending}>
            <SelectItem value={EMPTY_SECTION}>Без раздела</SelectItem>
            {preview.site.sections.map(section => <SelectItem key={section.id} value={section.id}>{section.name}</SelectItem>)}
          </Select>}
        </>} />
        {preview.target ? <BindingReportPane title={`${preview.site.name} · Совпавший отчёт`} report={preview.target} labels={preview.labels} />
          : <section className="rounded-md bg-surface-container-low p-4">
            <h3 className="text-title-medium">{preview.site.name}</h3>
            <p className="text-body-medium">{preview.hiddenDraft ? 'Черновик за ту же смену' : `Будет создан отчёт за эту смену · ${bindingHours(preview.source.hours)}`}</p>
          </section>}
      </div>
      {preview.hoursDiffer && preview.target && <RadioGroup label="Часы итогового отчёта" value={hoursFrom} onChange={setHours}
        disabled={bind.isPending} items={[
          { value: 'source', label: `${bindingHours(preview.source.hours)} из отчёта без стройки` },
          { value: 'target', label: `${bindingHours(preview.target.hours)} из совпавшего отчёта`, disabled: preview.target.hours === null },
        ]} />}
      </>}
    </div>
  </Modal>;
}
