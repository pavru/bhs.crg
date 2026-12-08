export function catalogBaseId(data: Record<string, unknown>): string | undefined {
  const ref = data._baseRef;
  if (typeof ref === 'string') return ref;
  if (ref && typeof ref === 'object' && 'id' in ref && typeof ref.id === 'string') return ref.id;
}

/** Уровни идут от ближайшего к дальнему. Собственное значение, включая null, перекрывает основу. */
export function mergeCatalogBaseData(layers: readonly Record<string, unknown>[]): Record<string, unknown> {
  const result = Object.fromEntries([...layers].reverse().flatMap(layer => Object.entries(layer)));
  delete result._baseRef;
  return result;
}
