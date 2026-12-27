import { useState } from 'react';
import { useWorkTypeNames } from '@/shared/api/planningEstimates';
import { useUnitFactor, useWorkTypeChoices, workTypeChoice, type RateChoice, type RateMatch, type WorkTypeChoice } from '@/shared/api/planningMatches';
import { apiError } from '@/shared/utils/apiError';
import { formatInput } from '@/shared/format/format';
import { parseFactor } from './matchRows';

/**
 * Выбор вида работы и пересчёт единицы (макет П1 1г): вид работы, обе единицы и коэффициент между ними, пример на
 * строке. Коэффициент предлагает сервер тем же правилом, что у сопоставления (D8 `plan-31`); набранный руками —
 * главнее. Не выводится — поле пустое, и причина сказана словами сервера: единица вместо неизвестного дала бы план
 * во сто раз меньше.
 */
export function useRateChoice(initial: Pick<RateMatch, 'sourceUnit' | 'workTypeId' | 'unitId' | 'unitName' | 'factor' | 'issue'>) {
  const types = useWorkTypeChoices();
  const [workTypeId, setWorkTypeId] = useState(initial.workTypeId);
  const [input, setInput] = useState<{ unitId: string | null; value: string }>(
    () => ({ unitId: initial.unitId, value: formatInput(initial.factor) }),
  );
  const savedChoice = workTypeId === initial.workTypeId;
  const listed = types.data?.items.find(t => t.id === workTypeId);
  // Сохранённый UUID может принадлежать прежнему корню, даже если варианты выбора идут из точного.
  const savedTypes = useWorkTypeNames(savedChoice && !listed);
  const savedRecord = savedChoice ? savedTypes.data?.records.get(workTypeId) : undefined;
  const chosen = listed ?? (savedRecord && !savedRecord.archived ? workTypeChoice(savedRecord) : null);
  // Список шаблонов проверяет вид и единицу. Сохраняем единицу только у действующей пары.
  const keepSavedUnit = savedChoice && initial.issue === null;
  const unitId = chosen && (keepSavedUnit ? initial.unitId : chosen.unitId);
  const unitName = chosen && (keepSavedUnit ? initial.unitName : chosen.unitName);
  // При перечитывании списка единица может поменяться в открытой форме. Ввод относится к прежнему UUID.
  if (unitId !== null && input.unitId !== unitId) {
    setInput({ unitId, value: '' });
  }
  const typed = input.unitId === unitId ? input.value : '';
  const suggestion = useUnitFactor(initial.sourceUnit, unitId);
  const suggested = suggestion.data?.factor ?? null;
  const factor = typed.trim() ? parseFactor(typed) : suggested;

  // Почему сопоставить нельзя — словами; `null` — можно.
  const missing = !chosen ? 'Выберите вид работы.'
    : !unitId ? `У вида работы «${chosen.name}» нет единицы измерения — её задают в классификаторе.`
    : typed.trim() && factor === null ? 'Коэффициент — число больше нуля.'
    : factor === null && suggestion.isPending ? 'Считаем коэффициент…'
    : factor === null ? suggestion.data?.reason ?? (suggestion.isError ? apiError(suggestion.error, 'Коэффициент не посчитался') : 'Назовите коэффициент.')
    : null;
  // Без factor сервер может сохранить уже записанный коэффициент, даже когда форма показывает другой.
  const choice: RateChoice | null = missing === null && chosen
    ? { workTypeId: chosen.id, unitId, factor }
    : null;

  function pick(id: string) {
    setWorkTypeId(id);
    setInput({ unitId: null, value: '' });
  }

  return {
    types, chosen, workTypeId, typed, suggested, factor, missing, choice, unitName, sourceUnit: initial.sourceUnit,
    pick,
    type: (value: string) => setInput({ unitId, value }),
    /** Новый вид работы заведён из окна — он и выбран. */
    created: (made: WorkTypeChoice) => pick(made.id),
  };
}

export type RateChoiceState = ReturnType<typeof useRateChoice>;
