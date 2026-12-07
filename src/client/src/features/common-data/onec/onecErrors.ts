import { isAxiosError } from 'axios';
import { OnecContextChanged } from '@/shared/api/onecNomenclature';
import { apiError } from '@/shared/utils/apiError';

const messages: Record<string, string> = {
  'source-changed': 'Источник 1С изменился.',
  'generation-changed': 'Опубликован новый полный снимок.',
  'generation-unavailable': 'Запрошенный снимок больше недоступен.',
  'match-changed': 'Связь уже изменил другой оператор.',
  'match-absent': 'Связь уже снята.',
  'external-ineligible': 'Позиция 1С больше недоступна для сопоставления.',
  'target-ineligible': 'Выбранная карточка BHS.CRG больше недоступна для сопоставления.',
  'target-role-unavailable': 'В BHS.CRG не настроен справочник номенклатуры.',
  'source-not-active': 'Обмен уже запущен или подключение выключено.',
};

export const onecHttpStatus = (error: unknown) => isAxiosError(error) ? error.response?.status : undefined;

export function onecError(error: unknown, fallback: string) {
  if (error instanceof OnecContextChanged) return messages['source-changed'];
  const code: unknown = isAxiosError(error) ? error.response?.data?.code : undefined;
  return typeof code === 'string' && messages[code] ? messages[code] : apiError(error, fallback);
}
