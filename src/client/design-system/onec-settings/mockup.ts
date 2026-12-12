import type { LiveMockup } from '../mockup-model';

export const onecSettingsMockup: LiveMockup = {
  id: 'onec-system-connection-settings',
  title: 'Параметры системы · Подключение к 1С',
  kind: 'design',
  entry: 'onec-settings.html',
  pages: [
    { path: 'a', title: 'А · Форма в разделе' },
    { path: 'b', title: 'Б · Пошаговая настройка' },
    { path: 'c', title: 'В · Сверка в боковой панели' },
  ],
  aliases: [],
  reference: 'openspec/changes/archive/2026-12-13-onec-system-connection-settings/design.md · D1–D4',
};
