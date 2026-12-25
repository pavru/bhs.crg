import type { SchemaField, TypstRender } from '@/shared/api/schema';

const FIELD_JSON = Symbol('fieldJson');
export type StoredField = { [FIELD_JSON]: string };

function isStoredField(field: unknown): field is StoredField {
  return typeof field === 'object' && field !== null && FIELD_JSON in field;
}

export function serializeSchemaWithFieldJson(schema: Record<string, unknown>): string {
  const { fields, ...rest } = schema;
  if (!Array.isArray(fields) || !fields.some(isStoredField)) return JSON.stringify(schema);
  const declarations = fields.map(field => isStoredField(field) ? field[FIELD_JSON] : JSON.stringify(field) ?? 'null');
  const other = JSON.stringify(rest).slice(1, -1);
  return `{"fields":[${declarations.join(',')}]${other ? `,${other}` : ''}}`;
}

export function unchangedLocalProtectedFields(
  fields: readonly SchemaField[], persisted: readonly SchemaField[], original: readonly SchemaField[],
  protectedKeys: ReadonlySet<string>, originalJson?: Readonly<Record<number, string>> | null,
): ReadonlyMap<SchemaField, SchemaField | StoredField> {
  const kept = new Map<SchemaField, SchemaField | StoredField>();
  if (protectedKeys.size === 0) return kept;
  const savedByKey = new Map(persisted.map((field, i) => [field.key, i]));
  for (const field of fields) {
    if (!protectedKeys.has(field.key)) continue;
    const index = savedByKey.get(field.key);
    // Старую декларацию можно оставить как есть. Берём её до нормализации редактором.
    if (index !== undefined && JSON.stringify(field) === JSON.stringify(persisted[index])) {
      const raw = originalJson?.[index];
      kept.set(field, raw === undefined ? original[index] : { [FIELD_JSON]: raw });
    }
  }
  return kept;
}

export function withProtectedSchemaEdits(
  source: Record<string, unknown>, titles: ReadonlyMap<string, string>, typstRenders?: TypstRender[],
  originalJson?: Readonly<Record<number, string>> | null,
): Record<string, unknown> {
  const schema = { ...source };
  if ((titles.size || originalJson) && Array.isArray(schema.fields)) {
    schema.fields = schema.fields.map((field, index) => {
      const title = titles.get(field?.key);
      if (title !== undefined && title !== field.title) return { ...field, title };
      const raw = originalJson?.[index];
      return raw === undefined ? field : { [FIELD_JSON]: raw };
    });
  }
  if (typstRenders) schema.typstRenders = typstRenders;
  return schema;
}
