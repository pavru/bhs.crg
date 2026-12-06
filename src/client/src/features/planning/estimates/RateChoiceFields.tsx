import { useState } from 'react';
import { Icon } from '@/shared/ui/Icon';
import { ArrowForward } from '@/shared/ui/icons';
import { NumberInput } from '@/shared/ui/NumberInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { apiError } from '@/shared/utils/apiError';
import { formatInput, formatQuantity } from '@/shared/format/format';
import type { RateChoiceState } from './useRateChoice';
import { groupPath, UNGROUPED, useWorkTypeGroups } from '@/shared/api/workTypeGroups';
import { useWorkTypeChoices } from '@/shared/api/planningMatches';

/** Строка-образец для примера пересчёта под полем: «9.4: 2,16 × 100 = 216 шт». */
export interface FactorSample {
  label: string;
  volume: number | null;
}

/** Поля выбора: вид работы, обе единицы и коэффициент, пример на строке — состояние держит {@link useRateChoice}. */
export function RateChoiceFields({ state, sample }: { state: RateChoiceState; sample?: FactorSample | null }) {
  const { types, chosen, factor, suggested, sourceUnit } = state;
  const [branch, setBranch] = useState('');
  const groups = useWorkTypeGroups(!!types.data && !types.data.missing);
  const activeBranch = branch === UNGROUPED || groups.data?.some(group => group.id === branch) ? branch : '';
  const filtered = useWorkTypeChoices(!!activeBranch, activeBranch);
  const choices = activeBranch ? filtered.data?.items : types.data?.items;
  const filteredError = activeBranch && filtered.isError
    ? apiError(filtered.error, 'Ветка классификатора не прочиталась') : undefined;
  const unit = chosen?.unitName ?? '…';
  const result = sample?.volume != null && factor !== null ? sample.volume * factor : null;
  return (
    <div className="grid gap-3 sm:grid-cols-2">
      {types.isError ? (
        <p role="alert" className="text-body-medium text-error">{apiError(types.error, 'Классификатор видов работ не прочитался')}</p>
      ) : types.data?.missing ? (
        // Классификатор не заведён ([WORK-59] [CORE-20.4]) — состояние экземпляра, а не поломка: поле недоступно,
        // слова сервера — подсказкой (причина и выход), без роли alert. «Классификатор пуст» здесь солгал бы:
        // в пустой можно завести вид работы, а в незаведённый — нет.
        <Select label="Вид работы" value="" onValueChange={state.pick} disabled
          placeholder="Классификатор не заведён" hint={types.data.missing.error}>
          {null}
        </Select>
      ) : (
        <div className="space-y-2">
          {groups.data && <Select variant="chip" aria-label="Группа видов работ" value={activeBranch}
            emptyItem="Все группы" onValueChange={setBranch}>
            <SelectItem value={UNGROUPED}>Без группы</SelectItem>
            {groups.data.map(group => <SelectItem key={group.id} value={group.id}>{groupPath(group)}</SelectItem>)}
          </Select>}
          {groups.isError && <p role="alert" className="text-body-small text-error">
            {apiError(groups.error, 'Группы видов работ не прочитались')}
          </p>}
          <Select label="Вид работы" value={state.workTypeId} onValueChange={state.pick} disabled={!choices?.length}
            error={filteredError}
            placeholder={!choices ? 'Читаем классификатор…' : choices.length ? 'Выберите вид работы'
              : activeBranch ? 'В этой ветке нет видов работ' : 'Классификатор пуст'}>
            {chosen && !choices?.some(item => item.id === chosen.id) && <SelectItem value={chosen.id} disabled>
              {chosen.name} · выбран вне ветки
            </SelectItem>}
            {choices?.map(t => <SelectItem key={t.id} value={t.id}>{t.code ? `${t.code} ${t.name}` : t.name}</SelectItem>)}
          </Select>
        </div>
      )}
      <div className="space-y-1">
        <span className="text-body-small text-on-surface-variant">Пересчёт единицы</span>
        <div className="flex items-center gap-2 text-body-medium text-on-surface">
          <span className="tabular-nums">{sourceUnit ?? 'без единицы'}</span>
          <Icon icon={ArrowForward} size={18} aria-hidden className="text-on-surface-variant" />
          <span>{unit}</span>
          <span className="text-on-surface-variant">×</span>
          <NumberInput value={state.typed} onChange={state.type} label="Коэффициент пересчёта" className="w-24"
            placeholder={suggested !== null ? formatInput(suggested) : '?'} disabled={!chosen} />
        </div>
        {chosen && (
          <p className="text-body-small text-on-surface-variant">
            {result !== null && sample
              ? <>например, {sample.label}: {formatQuantity(sample.volume!)} × {formatQuantity(factor!)} = <b className="font-medium text-on-surface">{formatQuantity(result)} {unit}</b></>
              : factor !== null ? `сколько «${unit}» в одной «${sourceUnit ?? 'единице расценки'}»` : null}
            {factor !== null && !state.typed.trim() && ' · коэффициент предложен единицами'}
          </p>
        )}
      </div>
    </div>
  );
}
