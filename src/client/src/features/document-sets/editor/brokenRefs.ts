import { isFieldRef } from '@/shared/api/types';
import type { ResolutionDiagnostic } from '@/shared/api/documentSets';

// ── Обнаружение неразрешённых ссылок в значениях ────────────────────────────
// Выделено из editor/index.tsx (#490). Отдельно от бейджа: чистая функция и компонент в одном
// модуле — это ровно то, на что справедливо ругается react-refresh.

export function containsRef(v: unknown): boolean {
  if (isFieldRef(v)) return true;
  if (Array.isArray(v)) return v.some(containsRef);
  if (v != null && typeof v === 'object') return Object.values(v).some(containsRef);
  return false;
}

export function brokenRefCountsByField(paths: Set<string>): Map<string, number> {
  const counts = new Map<string, number>();
  for (const path of paths) {
    const key = path.split(/[.[]/)[0];
    counts.set(key, (counts.get(key) ?? 0) + 1);
  }
  return counts;
}

function referenceAtPath(value: unknown, parts: string[]) {
  for (const key of parts) {
    if (isFieldRef(value)) return value;
    if (value === null || typeof value !== 'object' || !Object.hasOwn(value, key)) return undefined;
    value = (value as Record<string, unknown>)[key];
  }
  return isFieldRef(value) ? value : undefined;
}

export function invalidSourceDiagnosticsByField(
  diagnostics: ResolutionDiagnostic[] | undefined,
  saved: unknown,
  edited: unknown,
) {
  const byField = new Map<string, ResolutionDiagnostic[]>();
  for (const item of diagnostics ?? []) {
    if (item.code !== 'invalid-source-data') continue;
    // Диагностика относится к сохранённой ссылке по этому пути. Редактирование
    // может заменить её или сдвинуть индексы, сохранив другие ссылки в поле.
    const parts = item.path.replace(/\[(\d+)\]/gu, '.$1').split('.');
    const previous = referenceAtPath(saved, parts);
    const current = referenceAtPath(edited, parts);
    if (!previous || !current || previous.$ref !== current.$ref
      || previous.entryId !== current.entryId || previous.instanceId !== current.instanceId
      || previous.fieldKey !== current.fieldKey) continue;
    const key = parts[0];
    const errors = byField.get(key);
    if (errors) errors.push(item);
    else byField.set(key, [item]);
  }
  return byField;
}
