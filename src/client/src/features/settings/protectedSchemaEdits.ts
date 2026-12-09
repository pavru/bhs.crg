import type { TypstRender } from '@/shared/api/schema';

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
