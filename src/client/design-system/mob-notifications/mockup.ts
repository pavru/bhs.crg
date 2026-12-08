import type { LiveMockup } from '../mockup-model';

export const fieldNotificationsMockup: LiveMockup = {
  id: 'mob-field-notifications',
  title: 'Уведомления полевого клиента',
  kind: 'design',
  entry: 'mob-notifications.html',
  pages: [
    { path: 'a', title: 'А · Профиль', width: 900, height: 900 },
    { path: 'b', title: 'Б · После привязки', width: 900, height: 900 },
    { path: 'c', title: 'В · При событии', width: 900, height: 900 },
  ],
  aliases: [],
  reference: 'openspec/changes/archive/2026-12-08-mob-field-notifications/design.md · D5',
};
