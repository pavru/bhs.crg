import { newLocalId } from '@/shared/utils/localId';

export const variants = {
  a: { name: 'Реестр и редактор', idea: 'Выберите строку в списке. В вебе её реквизиты рядом, в Field — на отдельном экране.' },
  b: { name: 'Правка в карточке', idea: 'Раскройте нужную работу на месте. Соседние строки остаются в отчёте.' },
  c: { name: 'Правка со сверкой', idea: 'Сначала измените состав, затем проверьте разницу и отправьте весь отчёт.' },
} as const;
export type Variant = keyof typeof variants;
export const statuses = ['Принят', 'Подан', 'Возвращён', 'Черновик'] as const;
export type Status = typeof statuses[number];
export const scenarios = {
  accepted: 'Принят · открытый период',
  submitted: 'Подан · открытый период',
  returned: 'Возвращён · открытый период',
  draft: 'Черновик · открытый период',
  closed: 'Принят · закрытый период',
  plain: 'Подан · стройка без разделов',
} as const;
export type Scenario = keyof typeof scenarios;
export const reportKey = (variant: Variant, scenario: Scenario) => `work66/${variant}/${scenario}`;
export const overall = 'site';
export const levels: Record<string, string> = { site: 'По стройке в целом', one: 'Корпус 1', two: 'Корпус 2' };
export const types = {
  cable: { name: 'Прокладка кабеля', unit: 'м', options: ['В лотке', 'В трубе'] },
  light: { name: 'Монтаж светильника', unit: 'шт.', options: ['Накладной', 'Встраиваемый'] },
  check: { name: 'Осмотр трассы', unit: 'компл.', options: [] },
} as const;
export type Kind = keyof typeof types;
export type Line = {
  id: string; kind: Kind; option: string; level: string; amount: string; note: string; photos: number;
  assignment?: { id: string; kind: Kind; level: string };
};
export type Report = { status: Status; rows: Line[]; version: number; mark?: string; closed?: boolean };
export type Delivery = 'queued' | 'conflict' | 'refused';
export type Operation = { state: Delivery; rows: Line[]; base: Line[]; time: string; retry?: boolean };
export type Snapshot = { report: Report; job?: Operation };

export function blank(level: string, id: string = newLocalId()): Line {
  return { id, kind: 'check', level, option: '', amount: '', note: '', photos: 0 };
}
export function fromTask(scenario: Scenario, level: string): Line {
  return {
    ...blank(level), kind: 'cable', option: 'В лотке', amount: '8',
    assignment: { id: level === overall || scenario === 'plain' ? 'З-186' : 'З-187', kind: 'cable', level },
  };
}
export function seed(scenario: Scenario): Snapshot {
  const level = scenario === 'plain' ? overall : 'one';
  const status = scenario === 'draft' ? 'Черновик' : scenario === 'returned' ? 'Возвращён'
    : scenario === 'submitted' || scenario === 'plain' ? 'Подан' : 'Принят';
  return { report: { status, version: 7, closed: scenario === 'closed', rows: [
    { ...fromTask(scenario, level), id: 'L1', amount: '24', note: 'От щита до поворота', photos: 2,
      assignment: { id: 'З-184', level, kind: 'cable' } },
    { ...blank(overall, 'L2'), amount: '1', note: 'Осмотр на вводе' },
  ] } };
}
export const losesLink = (row: Line) => Boolean(row.assignment
  && (row.assignment.kind !== row.kind || row.assignment.level !== row.level));
export const same = (left: Line[], right: Line[]) => JSON.stringify(left) === JSON.stringify(right);

export function apply(report: Report, rows: Line[]): Report {
  if (same(report.rows, rows)) return report;
  const status = report.status === 'Принят' ? 'Подан' : report.status;
  const mark = report.status === 'Принят' ? 'Изменение принятого'
    : report.status === 'Подан' ? report.mark ?? 'Правка после подачи' : undefined;
  return { ...report, status, mark, version: report.version + 1,
    rows: rows.map(row => losesLink(row) ? { ...row, assignment: undefined } : row) };
}
export function concurrent(report: Report): Report {
  return { ...report, version: report.version + 1, rows: [
    ...report.rows.map((row, i) => i === 0 ? { ...row, amount: '28' } : row),
    { ...blank(overall, 'L-office'), amount: '2', note: 'Дополнительная запись менеджера' },
  ] };
}
export function differences(base: Line[], rows: Line[]) {
  return [
    ...base.filter(row => !rows.some(item => item.id === row.id))
      .map(row => `Удалена: ${types[row.kind].name}${row.assignment ? ` · без вклада в ${row.assignment.id}` : ''}`),
    ...rows.flatMap(row => {
      const was = base.find(item => item.id === row.id);
      if (!was) return [`Добавлена: ${types[row.kind].name} · ${levels[row.level]}`];
      if (same([was], [row])) return [];
      return [`Изменена: ${types[was.kind].name} → ${types[row.kind].name} · ${row.amount} ${types[row.kind].unit}${losesLink(row) ? ` · связь с ${row.assignment?.id} будет снята` : ''}`];
    }),
  ];
}
