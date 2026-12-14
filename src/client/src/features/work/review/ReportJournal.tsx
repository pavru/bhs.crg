import { useReviewJournal, type ReviewJournalEntry } from '@/shared/api/workReview';
import { Banner } from '@/shared/ui/Banner';
import { JournalFeed } from '@/shared/ui/JournalFeed';
import { apiError } from '@/shared/utils/apiError';

const titleByKind: Record<string, string> = {
  created: 'Отчёт создан', updated: 'Отчёт изменён', deleted: 'Отчёт удалён',
  submitted: 'Отчёт подан', 'auto-submitted': 'Отчёт подан автоматически',
  'field-receipt': 'Получена подача с телефона',
  accepted: 'Отчёт принят', returned: 'Возвращён на правку', 'crew-approved': 'Бригада сверена',
  corrected: 'Отчёт исправлен после закрытия', 'accepted-changed': 'Принятый отчёт изменён',
  'manager-edited': 'Правка строк менеджером', 'same-person': 'Ввёл и принял один человек',
  'notify-none': 'Сотрудника не удалось уведомить',
  'unlisted-bound': 'Отчёт без стройки привязан',
  'unlisted-bound-hours-conflict': 'Отчёт без стройки привязан. Проверьте часы',
};

const editKinds = new Set(['updated', 'accepted-changed', 'corrected']);

const fieldTitles: Record<string, string> = {
  hours: 'Часы', note: 'Примечание', volume: 'Объём', workDescription: 'Описание работы', comment: 'Комментарий',
  workTypeId: 'Вид работы', unitId: 'Единица измерения', dailyAssignmentId: 'Связь с заданием', position: 'Номер строки',
};

function showValue(value: unknown) {
  return typeof value === 'string' || typeof value === 'number' ? String(value) : '—';
}

function journalDetails(entry: ReviewJournalEntry) {
  const changes = entry.changes?.filter(change => Object.hasOwn(fieldTitles, change.field)) ?? [];
  if (!changes.length) return entry.comment;
  return <>
    {entry.comment && <p>{entry.comment}</p>}
    <ul className="list-disc ps-4">
      {changes.map(({ line, lineNumber, lineTitle, field, before, after, beforeLabel, afterLabel }) => {
        const row = line ? [`Строка ${lineNumber ?? line}`, lineTitle].filter(Boolean).join(' · ') + ' · ' : '';
        const from = beforeLabel ?? showValue(field === 'position' && typeof before === 'number' ? before + 1 : before);
        const to = afterLabel ?? showValue(field === 'position' && typeof after === 'number' ? after + 1 : after);
        return <li key={`${line ?? 'report'}/${field}`}>{row}{fieldTitles[field]} · {from} → {to}</li>;
      })}
    </ul>
  </>;
}

export function ReportJournal({ id, nonProjectVersion, entries }: {
  id: string; nonProjectVersion?: string; entries?: ReviewJournalEntry[];
}) {
  const journal = useReviewJournal(id, nonProjectVersion, entries === undefined);
  const items = entries ?? journal.data;
  return <section className="min-w-0 space-y-3" aria-label="Журнал отчёта">
    <h2 className="text-title-medium">Журнал</h2>
    {entries === undefined && journal.isPending && <p role="status" className="text-body-small text-on-surface-variant">Загрузка журнала…</p>}
    {entries === undefined && journal.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void journal.refetch() }]}>
      {apiError(journal.error, 'Не удалось загрузить журнал.')}
    </Banner>}
    {items && <JournalFeed entries={items.map(entry => {
      const emptySave = nonProjectVersion !== undefined && entry.kind === 'updated' && entry.changes?.length === 0;
      const title = emptySave ? 'Отчёт сохранён без изменений' :
        Object.hasOwn(titleByKind, entry.kind) ? titleByKind[entry.kind] : entry.kind;
      return {
        sequence: entry.seq, title: entry.afterSubmission ? `${title} · правка после подачи` : title,
        author: entry.author.name, executor: entry.enteredFor ? entry.executor.name : undefined,
        serverTime: entry.serverTime, deviceTime: entry.deviceTime,
        note: nonProjectVersion !== undefined && editKinds.has(entry.kind) ? journalDetails(entry) : entry.comment,
      };
    })} />}
  </section>;
}
