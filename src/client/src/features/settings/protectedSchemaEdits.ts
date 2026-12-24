import type { SchemaField, TypstRender } from '@/shared/api/schema';

export function unchangedLocalProtectedFields(
  fields: readonly SchemaField[], persisted: readonly SchemaField[], original: readonly SchemaField[],
  protectedKeys: ReadonlySet<string>,
): ReadonlyMap<SchemaField, SchemaField> {
  const kept = new Map<SchemaField, SchemaField>();
  if (protectedKeys.size === 0) return kept;
  const savedByKey = new Map(persisted.map((field, i) => [field.key, i]));
  for (const field of fields) {
    if (!protectedKeys.has(field.key)) continue;
    const index = savedByKey.get(field.key);
    // Старую декларацию можно оставить как есть. Берём её до нормализации редактором.
    if (index !== undefined && JSON.stringify(field) === JSON.stringify(persisted[index]))
      kept.set(field, original[index]);
  }
  return kept;
}

export function withProtectedSchemaEdits(
  source: Record<string, unknown>, titles: ReadonlyMap<string, string>, typstRenders?: TypstRender[],
): Record<string, unknown> {
  const schema = { ...source };
  if (titles.size && Array.isArray(schema.fields)) {
    schema.fields = schema.fields.map(field => {
      const title = titles.get(field.key);
      return title === undefined ? field : { ...field, title };
    });
  }
  if (typstRenders) schema.typstRenders = typstRenders;
  return schema;
}
