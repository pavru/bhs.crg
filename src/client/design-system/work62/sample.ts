export const variants = [
  { value: 'a', label: 'А · Таблица дня' },
  { value: 'b', label: 'Б · Список и детали' },
  { value: 'c', label: 'В · Карточки сотрудников' },
] as const;
export const scenarios = [
  { value: 'assigned', label: 'Источник настроен' },
  { value: 'choose', label: 'Нужно выбрать график' },
  { value: 'manual', label: 'Без Plan' },
] as const;
export type Variant = (typeof variants)[number]['value'];
export type Scenario = (typeof scenarios)[number]['value'];

export const sites = [
  { id: 'mayak', name: 'ЖК «Маяк»', today: '2026-12-07', zone: 'Москва', sections: ['Корпус 1 · Этаж 2', 'Корпус 1 · Этаж 3', 'Щитовая'] },
  { id: 'sever', name: 'БЦ «Север»', today: '2026-12-08', zone: 'Владивосток', sections: ['Этаж 1', 'Вводно-распределительное устройство'] },
];
export type Site = (typeof sites)[number];
export const workers = [
  { id: 'ivanov', name: 'Алексей Иванов', initials: 'АИ' },
  { id: 'petrova', name: 'Марина Петрова', initials: 'МП' },
  { id: 'sokolov', name: 'Денис Соколов', initials: 'ДС' },
  { id: 'kim', name: 'Артём Ким', initials: 'АК' },
];
export type Worker = (typeof workers)[number];
export const schedules = [
  { id: 'main', name: 'Электромонтаж · основной' },
  { id: 'alternative', name: 'Электромонтаж · второй этап' },
];
export const workTypes = [
  { name: 'Монтаж кабельного лотка', unit: 'м' },
  { name: 'Установка распределительных коробок', unit: 'шт.' },
  { name: 'Маркировка кабельных линий', unit: 'шт.' },
  { name: 'Проверка цепей освещения', unit: 'шт.' },
  { name: 'Монтаж светильников', unit: 'шт.' },
];

export type RowState = 'assigned' | 'pending' | 'completed' | 'excluded';
export type BalanceState = 'assigned' | 'pending' | 'completed';
export interface Row {
  id: string;
  employee: string;
  work: string;
  section: string;
  unit: string;
  volume: number | null;
  state: RowState;
  stateBeforeExclusion?: Exclude<RowState, 'excluded'>;
  scheduleState?: BalanceState;
  source: 'plan' | 'manual';
}

export interface Balance {
  work: string;
  unit: string;
  total: number;
  accepted: number;
  submitted: number;
  remaining: number;
  available: number;
  state: BalanceState;
  crewReview?: boolean;
}

const mainBalances: Balance[] = [
  { work: 'Прокладка кабеля', unit: 'м', total: 80, accepted: 20, submitted: 60, remaining: 60, available: 0, state: 'pending' },
  { work: 'Монтаж кабельного лотка', unit: 'м', total: 180, accepted: 64, submitted: 32, remaining: 116, available: 84, state: 'assigned' },
  { work: 'Установка распределительных коробок', unit: 'шт.', total: 38, accepted: 12, submitted: 6, remaining: 26, available: 20, state: 'assigned' },
];

export function balancesFor(site: Site, schedule: string): Balance[] {
  if (!schedule) return [];
  if (schedule === 'alternative' || site.id === 'sever') return [
    { work: 'Монтаж светильников', unit: 'шт.', total: 32, accepted: 8, submitted: 4, remaining: 24, available: 20, state: 'assigned', crewReview: true },
    { work: 'Проверка цепей освещения', unit: 'шт.', total: 16, accepted: 0, submitted: 0, remaining: 16, available: 16, state: 'assigned' },
  ];
  return mainBalances;
}

export function rowsFor(site: Site, schedule: string, day: string): Row[] {
  const section = site.sections[0];
  const manual: Row = {
    id: 'manual-mark', employee: 'petrova', work: 'Маркировка кабельных линий', section: '',
    unit: 'шт.', volume: 12, state: 'assigned', source: 'manual',
  };
  if (!schedule) return site.id === 'mayak' ? [manual] : [];
  if (site.id === 'sever' || schedule === 'alternative') return [
    { id: 'lights', employee: 'ivanov', work: 'Монтаж светильников', section, unit: 'шт.', volume: 10, state: 'assigned', source: 'plan' },
    { id: 'check', employee: 'sokolov', work: 'Проверка цепей освещения', section, unit: 'шт.', volume: null, state: 'assigned', source: 'plan' },
    ...(site.id === 'mayak' ? [manual] : []),
  ];
  const rows: Row[] = [
    { id: 'tray', employee: 'ivanov', work: 'Монтаж кабельного лотка', section, unit: 'м', volume: 32, state: 'assigned', source: 'plan' },
    { id: 'boxes', employee: 'ivanov', work: 'Установка распределительных коробок', section, unit: 'шт.', volume: null, state: 'assigned', source: 'plan' },
    { ...manual, state: day < '2026-12-08' ? 'completed' : 'assigned' },
    { id: 'boxes-p', employee: 'petrova', work: 'Установка распределительных коробок', section: site.sections[1], unit: 'шт.', volume: 8, state: 'assigned', source: 'plan' },
    { id: 'check-s', employee: 'sokolov', work: 'Проверка цепей освещения', section: 'Щитовая', unit: 'шт.', volume: null, state: 'assigned', source: 'manual' },
  ];
  return day < '2026-12-08' ? rows.concat({
    id: 'cable-today', employee: 'ivanov', work: 'Прокладка кабеля', section, unit: 'м', volume: 60,
    state: 'assigned', scheduleState: 'pending', source: 'plan',
  }) : rows;
}

export function nextDay(day: string) {
  const date = new Date(`${day}T00:00:00Z`);
  date.setUTCDate(date.getUTCDate() + 1);
  return date.toISOString().slice(0, 10);
}

export function quantity(value: number | null, unit: string) {
  return value === null ? '—' : `${value.toLocaleString('ru-RU')} ${unit}`;
}
