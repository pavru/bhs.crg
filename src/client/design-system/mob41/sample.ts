export const variants = {
  a: { label: 'А · Мои задания', instruction: 'Откройте «Задания» в нижней навигации. Выберите работу и смену.' },
  b: { label: 'Б · Список смен', instruction: 'Откройте «Задания на дату» над списком смен в «Моих отчётах».' },
  c: { label: 'В · Из черновика', instruction: 'Откройте дневной черновик и нажмите «Из задания» в разделе «Работы».' },
} as const;

export type Variant = keyof typeof variants;
export type Network = 'online' | 'offline' | 'rollback';
export type Shift = 'day' | 'night';
export type ReportStatus = 'draft' | 'submitted' | 'accepted';
export type SiteId = 'east' | 'west';

export const today = '2026-12-07';
export const previousDay = '2026-12-06';
export const nextDay = '2026-12-08';
export const sites = {
  east: { title: 'ЖК «Маяк»', city: 'Владивосток', today },
  west: { title: 'БЦ «Север»', city: 'Москва', today: previousDay },
} as const;
export const siteIds: SiteId[] = ['east', 'west'];

export const shifts = {
  day: { label: 'Дневная смена', time: '08:00–20:00' },
  night: { label: 'Ночная смена', time: '20:00–08:00 следующего дня' },
} as const;
export const shiftIds: Shift[] = ['day', 'night'];

export interface Work {
  id: string;
  site: SiteId;
  title: string;
  section: string;
  unit: string;
  plan?: string;
}

export interface Report {
  id: string;
  site: SiteId;
  date: string;
  shift: Shift;
  status: ReportStatus;
}

export interface Line {
  id: string;
  report: string;
  work: Work;
  fact: string | null;
  delivery: 'local' | 'queued' | 'synced';
}

export const reportKey = (site: SiteId, date: string, shift: Shift) => `${site}/${date}/${shift}`;
export const lineKey = (report: Report, work: Work) => `${report.id}/${work.id}`;

export function newReport(site: SiteId, date: string, shift: Shift): Report {
  return { id: reportKey(site, date, shift), site, date, shift, status: 'draft' };
}

const cable: Work = { id: 'cable', site: 'east', title: 'Прокладка кабеля ВВГнг-LS', section: 'Корпус 2 · этаж 3', unit: 'м', plan: '80' };
const boxes: Work = { id: 'boxes', site: 'east', title: 'Монтаж распаечных коробок', section: 'Корпус 2 · этаж 3', unit: 'шт.' };
const tray: Work = { id: 'tray', site: 'west', title: 'Монтаж кабельного лотка', section: 'Паркинг · уровень −1', unit: 'м', plan: '24' };

export function assignments(site: SiteId, date: string, shifted: boolean): Work[] {
  if (site === 'west') return date === previousDay ? [tray] : [];
  if (date === today) return shifted ? [boxes] : [cable, boxes];
  if (date === previousDay) return [boxes];
  return date === nextDay && shifted ? [cable] : [];
}

export interface DemoData {
  day: string;
  snapshots: Record<string, boolean>;
  reports: Report[];
  lines: Line[];
}

export function initialData(): DemoData {
  const day = newReport('east', today, 'day');
  const night: Report = { ...newReport('east', today, 'night'), status: 'submitted' };
  const west: Report = { ...newReport('west', previousDay, 'day'), status: 'accepted' };
  return {
    day: 'today',
    snapshots: { today: false, [today]: false, [previousDay]: false, [nextDay]: false },
    reports: [day, night, newReport('east', previousDay, 'night'), west],
    lines: [
      { id: lineKey(night, boxes), report: night.id, work: boxes, fact: '8', delivery: 'synced' },
      { id: lineKey(west, tray), report: west.id, work: tray, fact: '24', delivery: 'synced' },
    ],
  };
}

export function shortDate(date: string) {
  return new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', timeZone: 'UTC' }).format(new Date(date));
}

export function manualWork(site: SiteId): Work {
  return { id: 'manual', site, title: 'Установка подрозетников', section: 'Ручная работа', unit: 'шт.' };
}
