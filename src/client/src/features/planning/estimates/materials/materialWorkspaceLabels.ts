import type { MaterialSource, MaterialTarget } from '@/shared/api/planningMatches';

export const sourceLabel: Record<MaterialSource, string> = {
  standalone: 'Самостоятельная строка',
  embedded: 'Ресурс расценки',
};

export function materialTargetLabel(target: MaterialTarget | null): string {
  if (target === null) return 'Без привязки';
  if (target.missing) return 'Карточка отсутствует';
  const name = target.name ?? 'Карточка без названия';
  return target.archived ? `${name} (в архиве)` : name;
}
