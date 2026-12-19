import { isFieldRef, type FieldRef } from '@/shared/api/types';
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

function* referencePaths(value: unknown, path = ''): Generator<[string, FieldRef]> {
  if (isFieldRef(value)) yield [path, value];
  else if (Array.isArray(value)) {
    for (const [index, child] of value.entries()) yield* referencePaths(child, `${path}[${index}]`);
  } else if (value !== null && typeof value === 'object') {
    for (const [key, child] of Object.entries(value)) yield* referencePaths(child, path ? `${path}.${key}` : key);
  }
}

// Индексы строк могут меняться при удалении и перестановке. Ключи полей и цель
// ссылки должны совпадать, чтобы подсказка осталась у нужного источника.
function referenceKey(path: string, ref: FieldRef) {
  return JSON.stringify([path.replace(/\[\d+\]/gu, '[]'), ref.$ref, ref.entryId, ref.instanceId, ref.fieldKey]);
}

function pathsByReference(value: unknown) {
  const index = new Map<string, string[]>();
  for (const [path, ref] of referencePaths(value)) {
    const key = referenceKey(path, ref);
    const paths = index.get(key);
    if (paths) paths.push(path);
    else index.set(key, [path]);
  }
  return index;
}

function savedReferencePath(path: string, refs: Map<string, FieldRef>): string {
  // Резолвер может сообщить об ошибке внутри данных, раскрытых из сохранённой ссылки.
  while (path && !refs.has(path)) path = path.slice(0, Math.max(0, path.lastIndexOf('.'), path.lastIndexOf('[')));
  return path;
}

export function invalidSourceDiagnosticsByField(
  diagnostics: ResolutionDiagnostic[] | undefined,
  saved: unknown,
  edited: unknown,
) {
  const byField = new Map<string, ResolutionDiagnostic[]>();
  const sourceErrors = diagnostics?.filter(item => item.code === 'invalid-source-data');
  if (!sourceErrors?.length) return byField;

  const savedRefs = new Map(referencePaths(saved));
  const editedPaths = pathsByReference(edited);
  const seenPaths = new Set<string>();
  for (const item of sourceErrors) {
    const originalPath = savedReferencePath(item.path, savedRefs);
    const original = savedRefs.get(originalPath);
    if (!original) continue;
    const suffix = item.path.slice(originalPath.length);
    for (const basePath of editedPaths.get(referenceKey(originalPath, original)) ?? []) {
      const path = basePath + suffix;
      if (seenPaths.has(path)) continue;
      seenPaths.add(path);
      const key = path.split(/[.[]/)[0];
      const errors = byField.get(key);
      if (errors) errors.push({ ...item, path });
      else byField.set(key, [{ ...item, path }]);
    }
  }
  return byField;
}
