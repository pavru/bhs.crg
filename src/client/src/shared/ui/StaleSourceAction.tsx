import { useState } from 'react';
import { Icon } from './Icon';
import { CircularProgress } from './CircularProgress';
import { Refresh, Warning } from './icons';
import { useRecognizeSource, isManualGroupingConflict, recognitionRefusal, type RecognitionRefusal } from '@/shared/api/datasets';
import { staleReasonText } from '@/shared/api/datasetHelpers';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { RecognitionBlockedDialog } from '@/features/datasets/RecognitionBlockedDialog';
import { ruCount } from '@/shared/utils/pluralize';
import type { DataSetBindingSource } from '@/shared/api/types';
import { Tooltip } from './Tooltip';

/**
 * Чип «устарело» и действие «Перераспознать» у привязки к устаревшему источнику (issue #815).
 *
 * Один компонент на обе точки потребления — форму документа и форму записи каталога: строки
 * привязок там свои, но признак и действие обязаны выглядеть и вести себя одинаково. Чип взят
 * дословно из списка источников в наборах данных, где живёт та же метка.
 *
 * Действие адресное — перераспознаётся ИМЕННО этот источник. Файловое «Распознать заново» из формы
 * предлагать нельзя: оно способно стереть ручную корректировку разбиения всего набора, а уход в
 * наборы данных потерял бы несохранённые правки формы (и адреса у источника уровня комплекта там
 * попросту нет).
 */
export function StaleSourceAction({ source, canEdit }: { source: DataSetBindingSource | undefined; canEdit: boolean }) {
  const recognize = useRecognizeSource();
  const [confirm, setConfirm] = useState(false);
  const [refusal, setRefusal] = useState<RecognitionRefusal | null>(null);
  const [groupingConflict, setGroupingConflict] = useState(false);

  // Действие предлагаем ТОЛЬКО там, где оно существует: у источника не из PDF эндпоинт отбивает
  // вызов на входе, и кнопка вела бы в диалог отказа. Кто это решает — сервер: правило и есть
  // поведение перераспознавания (issue #815).
  if (!source?.recognitionStale) return null;
  const scope = source.recognizeScope ?? 'None';

  function run(confirmOverwrite?: boolean) {
    recognize.mutate({ sourceId: source!.id, confirm: confirmOverwrite }, {
      onError: err => {
        // Ручная правка разбиения дороже автораспознавания — 409 спрашивает, а не глотается.
        if (isManualGroupingConflict(err)) { setGroupingConflict(true); return; }
        setRefusal(recognitionRefusal(err));
      },
    });
  }

  return (
    <>
      <Tooltip content={staleReasonText(source.staleReason)}>
        <span
          className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded-xs text-label-small font-medium bg-warning-container text-on-warning-container shrink-0">
          <Icon icon={Warning} size={18} /> устарело
        </span>
      </Tooltip>
      {canEdit && scope !== 'None' && (
      <Tooltip content="Перераспознать источник">
        <button type="button" onClick={() => setConfirm(true)} disabled={recognize.isPending}
          className="p-1.5 rounded-xs text-warning state-layer focus-ring disabled-content shrink-0" aria-label="Перераспознать источник">
          {recognize.isPending ? <CircularProgress size={18} /> : <Icon icon={Refresh} size={18} />}
        </button>
      </Tooltip>
      )}

      <ConfirmDialog open={canEdit && confirm} onOpenChange={o => { if (!o) setConfirm(false); }}
        title="Перераспознать источник?"
        description={
          <div className="space-y-2">
            <p>{staleReasonText(source.staleReason)}.</p>
            {/* Масштаб называем прямо: у проекций ГОСТ-альбома перезапускается распознавание ВСЕГО
                набора — все его листы и все проекции разом. Умолчать значило бы обещать точечное
                действие там, где оно тратит минуты работы модели и переписывает соседние источники. */}
            <p>{scope === 'File'
              ? 'Распознавание запустится для всего набора — обновятся все его источники. Займёт несколько минут.'
              : 'Займёт несколько минут.'}</p>
            {/* Число привязок — честность, а не украшение: человек жмёт кнопку в СВОЁМ документе и
                не ждёт, что тронет данные в чужих. Счёт приходит с источником (issue #417). */}
            {(source.bindingCount ?? 0) > 1 && (
              <p>Источник используется не только здесь — на него ссылаются{' '}
                <b>{ruCount(source.bindingCount!, 'привязка', 'привязки', 'привязок')}</b>, данные обновятся везде.</p>
            )}
          </div>
        }
        confirmLabel="Перераспознать"
        onConfirm={() => run()} />

      <ConfirmDialog open={canEdit && groupingConflict} onOpenChange={o => { if (!o) setGroupingConflict(false); }}
        title="Разбиение было скорректировано вручную"
        description={<p>Повторное распознавание сотрёт ручные правки разбиения на документы. Продолжить?</p>}
        confirmLabel="Перераспознать"
        onConfirm={() => run(true)} />

      {canEdit && refusal && (
        <RecognitionBlockedDialog message={refusal.message} configurable={refusal.configurable}
          onClose={() => setRefusal(null)} />
      )}
    </>
  );
}
