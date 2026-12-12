export const variants = {
  a: { label: 'А · Реестр и подробности', note: 'Слева список, справа подробности и редактор. В Field подробности открываются отдельным экраном.' },
  b: { label: 'Б · Работа в карточке', note: 'Выдача на странице стройки. Монтажник вводит факт в карточке задания и видит общий отчёт смены.' },
  c: { label: 'В · Выдача и отчёт по шагам', note: 'Выдача с проверкой перед отправкой. Монтажник начинает со смены, выбирает работы и сверяет отчёт перед сохранением.' },
};
export type Variant = keyof typeof variants;
export const sites = ['ЖК Маяк', 'ТП Северная'];
export const date = '2026-12-12';
export const employee = 'Иван Соколов';
export const works = [
  { title: 'Прокладка кабеля', unit: 'м' },
  { title: 'Монтаж светильников', unit: 'шт.' },
  { title: 'Установка коробок', unit: 'шт.' },
];
export const roles = {
  manager: 'Менеджер своей стройки',
  director: 'Руководитель',
  previous: 'Менеджер с широким охватом',
};
export type Role = keyof typeof roles;
export const replies = {
  offline: 'Без сети',
  online: 'В сети · доставка разрешена',
  conflict: 'В сети · изменилась версия',
  closed: 'В сети · период закрылся',
  unsupported: 'В сети · сервер без разового обмена',
};
export type Reply = keyof typeof replies;
export type Shift = 'day' | 'night';
export const shifts: Record<Shift, string> = { day: 'Дневная', night: 'Ночная' };
export interface Assignment {
  id: string;
  site: string;
  day: string;
  work: number;
  section: string;
  plan: string;
  cancelled: boolean;
}
export interface Fact {
  assignment?: Assignment;
  title: string;
  unit: string;
  amount: string;
}
export interface Report {
  site: string;
  day: string;
  shift: Shift;
  hours: string;
  facts: Record<string, Fact>;
  status: 'draft' | 'submitted' | 'accepted';
  ordinaryDelivery?: boolean;
}
export type Failure = 'conflict' | 'closed' | 'unsupported';
export interface Pending {
  report: Report;
  failure?: Failure;
}
export interface Demo {
  serial: number;
  assignments: Assignment[];
  snapshot: Assignment[];
  reports: Record<string, Report>;
  queue: Record<string, Pending>;
}
export const whole = 'По стройке в целом';
export const isoLabel = (iso: string) => new Date(iso + 'T12:00:00').toLocaleDateString('ru-RU', { day: 'numeric', month: 'long' });
export const keyFor = (site: string, day: string, shift: Shift) => [site, day, shift].join('/');
export const reportName = (report: Pick<Report, 'site' | 'day' | 'shift'>) => [report.site, isoLabel(report.day), shifts[report.shift].toLowerCase() + ' смена'].join(' · ');
export const statusLabel = { draft: 'Черновик', submitted: 'Подан', accepted: 'Принят' };
export const failures: Record<Failure, string> = {
  conflict: 'Отчёт изменился на сервере. Перечитайте его перед повторной отправкой.',
  closed: 'Период закрыт. Введённые часы и объёмы сохранены на устройстве.',
  unsupported: 'Сервер пока не поддерживает разовый обмен. Факт дождётся восстановления возможности.',
};
export const initialDemo = (): Demo => {
  const first: Assignment = { id: 'З-241', site: sites[0], day: date, work: 1, section: 'Корпус 2', plan: '6', cancelled: false };
  return { serial: 242, assignments: [first], snapshot: [first], reports: {}, queue: {} };
};
export const loadDemo = (key: string) => {
  const data = localStorage.getItem(key);
  return data ? JSON.parse(data) as Demo : initialDemo();
};
export function ordinaryReport(): Report {
  return {
    site: sites[0], day: date, shift: 'day', hours: '8', status: 'submitted', ordinaryDelivery: true,
    facts: { ordinary: { title: works[2].title, amount: '4', unit: 'шт.' } },
  };
}
