export function schemaForCopy(schema: Record<string, unknown>): Record<string, unknown> {
  const copy = structuredClone(schema);
  delete copy.tags;
  if (Array.isArray(copy.fields)) {
    for (const field of copy.fields) {
      if (!field || typeof field !== 'object') continue;
      delete field.origin;
      delete field.moduleTitle;
      delete field.locked;
      delete field.referenceOnly;
      delete field.forAcceptance;
      if (field.tags) delete field.tags;
    }
  }
  return copy;
}
