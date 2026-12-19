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

export function invalidSourceDiagnosticsByField(diagnostics: ResolutionDiagnostic[] | undefined) {
  const byField = new Map<string, ResolutionDiagnostic[]>();
  for (const item of diagnostics ?? []) {
    if (item.code !== 'invalid-source-data') continue;
    const key = item.path.split(/[.[]/)[0];
    const errors = byField.get(key);
    if (errors) errors.push(item);
    else byField.set(key, [item]);
  }
  return byField;
}
