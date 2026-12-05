export const sites = [
  { id: 'east', name: 'РП «Восточная»' },
  { id: 'north', name: 'Склад «Северный»' },
] as const;

export const people = [
  { id: 'kim', name: 'Андрей Ким', number: '041', sites: ['east', 'north'], managed: true, archived: false, account: 'Не связана' },
  { id: 'orlova', name: 'Елена Орлова', number: '087', sites: ['east'], managed: true, archived: false, account: 'e.orlova' },
  { id: 'kim2', name: 'Андрей Ким', number: '122', sites: [], managed: false, archived: false, account: 'Не связана' },
  { id: 'belov', name: 'Илья Белов', number: '064', sites: [], managed: false, archived: true, account: 'Не связана' },
];

export type Person = (typeof people)[number];
export type Scenario = 'usual' | 'loading' | 'failure' | 'conflict' | 'access-lost';
export type Device = {
  id: string;
  observation: 'old' | 'zero' | 'unknown';
  closed?: 'lost' | 'dismissed' | 'retired';
  successor?: string;
};

export const initialDevices: Record<string, Device[]> = {
  kim: [{ id: '7B2E', observation: 'old' }, { id: '39AC', observation: 'zero' }],
  orlova: [{ id: '8D52', observation: 'unknown' }],
  kim2: [],
  belov: [{ id: '70D4', observation: 'old', closed: 'dismissed' }],
};

export const closeReason = {
  lost: 'Утеря телефона',
  dismissed: 'Увольнение',
  retired: 'Замена телефона',
};
