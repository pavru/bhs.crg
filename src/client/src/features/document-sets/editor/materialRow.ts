/**
 * Строка материала на вкладке документов качества: `key` — составной ключ идентичности (им связка и
 * заводится, и ищется), `label` — то же для человека, `idValues` — непустые значения для оценки
 * релевантности. Название единицы остаётся в подписи, а значимые справочные компоненты
 * (например, производитель) участвуют в оценке.
 *
 * Своим модулем, а не внутри вкладки: тип нужен и таблице, и модалке подбора, и самой вкладке.
 * Объяви его в любом из этих файлов — два других импортировали бы тип из модуля с компонентами, а
 * вкладка и модалка сослались бы друг на друга по кругу.
 */
import type { MaterialQualityLink } from '@/shared/api/qualityDocs';
import { SCOPE_PRIORITY } from '@/shared/api/types';

export interface MaterialRow {
  key: string;
  legacyKey?: string | null;
  materialTypeId?: string | null;
  label: string;
  idValues: string[];
}

export function materialLinkFor(row: MaterialRow, lookup: (key: string) => MaterialQualityLink | undefined) {
  const exact = lookup(row.key);
  const legacy = row.legacyKey ? lookup(row.legacyKey) : undefined;
  return legacy && (!exact || SCOPE_PRIORITY[legacy.scope] < SCOPE_PRIORITY[exact.scope]) ? legacy : exact;
}
