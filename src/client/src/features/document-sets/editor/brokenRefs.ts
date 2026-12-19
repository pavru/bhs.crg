import { isFieldRef, type FieldRef } from '@/shared/api/types';
import type { ResolutionDiagnostic } from '@/shared/api/documentSets';

const topField = (path: string) => path.split(/[.[]/)[0];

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
    const key = topField(path);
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

interface ReferenceOccurrence {
  key: string;
  ordinal: number;
}

function indexReferences(value: unknown) {
  const byPath = new Map<string, ReferenceOccurrence>();
  const byReference = new Map<string, string[]>();
  for (const [path, ref] of referencePaths(value)) {
    const key = referenceKey(path, ref);
    const paths = byReference.get(key) ?? [];
    byPath.set(path, { key, ordinal: paths.length });
    paths.push(path);
    byReference.set(key, paths);
  }
  return { byPath, byReference };
}

function savedReferencePath(path: string, refs: Map<string, ReferenceOccurrence>): string {
  // Резолвер может сообщить об ошибке внутри данных, раскрытых из сохранённой ссылки.
  while (path && !refs.has(path)) path = path.slice(0, Math.max(0, path.lastIndexOf('.'), path.lastIndexOf('[')));
  return path;
}

interface DiagnosticSources {
  schemaFields: readonly { key: string }[];
  boundFields: ReadonlySet<string>;
  pluginData: Record<string, unknown>;
}

function diagnosticFieldKeys(fields: DiagnosticSources['schemaFields'] = []) {
  const canonical = new Map<string, string | null>();
  for (const { key } of fields) {
    const folded = key.toLowerCase();
    canonical.set(folded, canonical.has(folded) ? null : key);
  }
  return (key: string) => canonical.get(key.toLowerCase()) ?? key;
}

export function invalidSourceDiagnosticsByField(
  diagnostics: ResolutionDiagnostic[] | undefined,
  saved: unknown,
  edited: unknown,
  sources?: DiagnosticSources,
) {
  const byField = new Map<string, ResolutionDiagnostic[]>();
  const sourceErrors = diagnostics?.filter(item => item.code === 'invalid-source-data');
  if (!sourceErrors?.length) return byField;

  const fieldKey = diagnosticFieldKeys(sources?.schemaFields);
  const externalFields = new Set([
    ...Object.keys(sources?.pluginData ?? {}),
    ...(sources?.boundFields ?? []),
  ].map(fieldKey));
  const savedRefs = indexReferences(saved).byPath;
  const editedPaths = indexReferences(edited).byReference;
  const seenPaths = new Set<string>();
  for (const item of sourceErrors) {
    const field = fieldKey(topField(item.path));
    let path = item.path;
    // Данные плагина и наборов подставляются при генерации. Их индексы не зависят от правки реквизитов.
    if (!externalFields.has(field)) {
      const originalPath = savedReferencePath(path, savedRefs);
      const original = savedRefs.get(originalPath);
      if (!original) continue;
      const editedPath = editedPaths.get(original.key)?.[original.ordinal];
      if (editedPath === undefined) continue;
      path = editedPath + path.slice(originalPath.length);
    }
    if (seenPaths.has(path)) continue;
    seenPaths.add(path);
    const errors = byField.get(field);
    if (errors) errors.push({ ...item, path });
    else byField.set(field, [{ ...item, path }]);
  }
  return byField;
}
