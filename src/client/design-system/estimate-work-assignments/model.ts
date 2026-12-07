export type Scenario = 'row' | 'suggested' | 'batch';
export type VolumeMode = 'explicit' | 'factor';

export const workTypes = [
  { id: 'profile', name: 'Монтаж профиля', unit: 'м', branch: 'Металлоконструкции / Монтаж' },
  { id: 'bolts', name: 'Установка анкерных болтов', unit: 'шт', branch: 'Металлоконструкции / Крепления' },
  { id: 'primer', name: 'Грунтование металла', unit: 'м²', branch: 'Защитные покрытия' },
  { id: 'weld', name: 'Сварка стыков профиля', unit: 'стык', branch: 'Металлоконструкции / Монтаж' },
  { id: 'quality', name: 'Контроль соединений', unit: 'шт', branch: '' },
];

export type WorkType = (typeof workTypes)[number];
export type Assignment = WorkType & { mode: VolumeMode; explicit: string; factor: string };

export const source = { number: '12', name: 'Монтаж металлоконструкций', unit: 'т', volume: 0.7 };

export const batchRows = [
  { id: '12', name: source.name, unit: source.unit, volume: source.volume },
  { id: '13', name: 'Монтаж рамы', unit: source.unit, volume: 0.5 },
  { id: '14', name: 'Монтаж стального настила', unit: 'м²', volume: 24 },
];

export const beginning = (scenario: Scenario): Assignment[] => [
  { ...workTypes[0], mode: 'explicit', explicit: scenario === 'row' ? '42' : '', factor: '' },
  { ...workTypes[1], mode: 'factor', explicit: '', factor: '20' },
];

function parse(value: string) {
  const cleaned = value.trim().replace(',', '.');
  if (!/^\d+(?:\.\d+)?$/.test(cleaned)) return null;
  const parsed = Number(cleaned);
  return Number.isFinite(parsed) ? parsed : null;
}

export function volume(assignment: Assignment, sourceVolume = source.volume): number | null {
  if (assignment.mode === 'explicit') return parse(assignment.explicit);
  const factor = parse(assignment.factor);
  return factor !== null && factor > 0 ? Math.round(sourceVolume * factor * 1e6) / 1e6 : null;
}
