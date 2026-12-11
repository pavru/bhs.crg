import { workReportEditingMockup } from './work66/mockup';
import { fieldNotificationsMockup } from './mob-notifications/mockup';
import type { LiveMockup } from './mockup-model';
import { systemManagedInstancesMockup } from './system-managed-instances/mockup';
import { systemManagedDefinitionsMockup } from './system-managed-definitions/mockup';

export const duplicatePaymentMockup: LiveMockup = {
  id: 'costs-invoice-duplicate-payment-block',
  title: 'Счёт · Проверка совпадений перед оплатой',
  kind: 'design',
  entry: 'duplicate-payment.html',
  pages: [
    { path: 'pair', title: 'А · Компактное окно пары' },
    { path: 'sheet', title: 'Б · Боковая панель совпадений' },
    { path: 'compare', title: 'В · Сверка двух карточек' },
  ],
  aliases: [],
  reference: 'openspec/changes/costs-invoice-duplicate-payment-block/design.md · D5',
};

export const paymentRequisitesMockup: LiveMockup = {
  id: 'costs-invoice-payment-requisites',
  title: 'Счёт · Обязательные реквизиты оплаты',
  kind: 'design',
  entry: 'payment-requisites.html',
  pages: [
    { path: 'items', title: 'А · Отдельные пункты' },
    { path: 'group', title: 'Б · Одна группа реквизитов' },
    { path: 'inline', title: 'В · Перечень рядом с первой частью' },
  ],
  aliases: [],
  reference: 'openspec/changes/costs-invoice-payment-requisites/design.md · D4',
};

const workEntryMockup: LiveMockup = {
  id: 'work-22-web-entry-ui',
  title: 'Веб-ввод отчёта · Р3',
  kind: 'design',
  entry: 'work22.html',
  pages: [
    { path: 'a', title: 'А · Реестр и сетка' },
    { path: 'b', title: 'Б · Карточки на одной странице' },
    { path: 'c', title: 'В · Ввод по шагам' },
  ],
  aliases: [],
  reference: 'openspec/changes/work-22-web-entry-ui/design.md · Раунд Р3',
};

export const planOffersMockup: LiveMockup = {
  id: 'plan-17-offers-ui',
  title: 'П3 · Коммерческие предложения и прайс-лист',
  kind: 'design',
  entry: 'plan-offers.html',
  pages: [
    { path: 'page', title: 'А · Карточка на всю страницу' },
    { path: 'split', title: 'Б · Реестр и карточка рядом' },
    { path: 'sections', title: 'В · Карточка по разделам' },
  ],
  aliases: [],
  reference: 'openspec/changes/plan-17-offers-ui/design.md',
};

const planCalendarsMockup: LiveMockup = {
  id: 'plan-18-calendars',
  title: 'П4 · Календари компании и стройки',
  kind: 'design',
  entry: 'plan-calendars.html',
  pages: [
    { path: 'year', title: 'А · Год целиком' },
    { path: 'quarter', title: 'Б · Квартал и подробности дня' },
    { path: 'exceptions', title: 'В · Исключения и обзор года' },
  ],
  aliases: [],
  reference: 'openspec/changes/archive/2026-11-24-plan-18-calendars/design.md · Раунд П4',
};

const planSchedulesMockup: LiveMockup = {
  id: 'plan-20-schedule-ui',
  title: 'П4 · Графики стройки',
  kind: 'design',
  entry: 'plan-schedules.html',
  pages: [
    { path: 'a', title: 'А · Рабочая таблица', width: 1440 },
    { path: 'b', title: 'Б · Список и карточка работы', width: 1440 },
    { path: 'c', title: 'В · Работы по разделам', width: 1440 },
  ],
  aliases: [],
  reference: 'openspec/changes/plan-20-schedule-ui/design.md · Раунд П4',
};

const workSummaryMockup: LiveMockup = {
  id: 'work-23-summary',
  title: 'Сводка · Р5',
  kind: 'design',
  entry: 'work23.html',
  pages: [
    { path: 'a', title: 'А · Компактный календарь', width: 1280 },
    { path: 'b', title: 'Б · Статусы словами', width: 1280 },
    { path: 'c', title: 'В · Календарь и подробности', width: 1280 },
  ],
  aliases: [],
  reference: 'openspec/changes/work-23-summary/design.md · Раунд Р5',
};

const planProgressMockup: LiveMockup = {
  id: 'plan-25-progress',
  title: 'П5 · Ход работ',
  kind: 'design',
  entry: 'plan-progress.html',
  pages: [
    { path: 'a', title: 'А · Общая таблица', width: 1440 },
    { path: 'b', title: 'Б · Строка и подробности', width: 1440 },
    { path: 'c', title: 'В · Работы по наличию данных', width: 1440 },
  ],
  aliases: [],
  reference: 'openspec/changes/plan-25-progress/design.md · Раунд П5',
};

const workCustomerFieldsMockup: LiveMockup = {
  id: 'work-24-customer-fields',
  title: 'Поля заказчика · Нужно к приёмке',
  kind: 'design',
  entry: 'work24.html',
  pages: [
    { path: 'a', title: 'А · Пометки рядом с полями' },
    { path: 'b', title: 'Б · Отдельная группа полей' },
    { path: 'c', title: 'В · Переход к незаполненным' },
  ],
  aliases: [],
  reference: 'openspec/changes/work-24-customer-fields/design.md',
};

const workMaterialsMockup: LiveMockup = {
  id: 'work-26-materials-hint',
  title: 'Материалы строки отчёта · Work-26',
  kind: 'design',
  entry: 'work26.html',
  pages: [
    { path: 'a', title: 'А · Ярусы в одном окне' },
    { path: 'b', title: 'Б · Источники на боковом листе' },
    { path: 'c', title: 'В · Подсказка в строке отчёта' },
  ],
  aliases: [],
  reference: 'openspec/changes/work-26-materials-hint/design.md',
};

export const liveMockups = [
  {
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
    reference: 'openspec/changes/onec-system-connection-settings/design.md · D1–D4',
  },
  systemManagedInstancesMockup,
  systemManagedDefinitionsMockup,
  {
    id: 'core-typed-classification-groups',
    title: 'Пользовательские деревья групп',
    kind: 'design',
    entry: 'classification-trees.html',
    pages: [
      { path: 'a', title: 'А · Из строки перечисления', width: 1440, height: 900 },
      { path: 'b', title: 'Б · Из общих данных', width: 1440, height: 900 },
      { path: 'c', title: 'В · Дерево рядом со списком', width: 1440, height: 900 },
    ],
    aliases: [],
    reference: 'openspec/changes/core-typed-classification-groups/design.md · D4',
  },
  {
    id: 'mob-field-version-compatibility',
    title: 'Обновление полевого приложения',
    kind: 'design',
    entry: 'field-version.html',
    pages: [
      { path: 'a', title: 'А · Карточка в отчётах' },
      { path: 'b', title: 'Б · Общая плашка' },
      { path: 'c', title: 'В · Индикатор связи' },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-field-version-compatibility/design.md · D5',
  },
  fieldNotificationsMockup,
  {
    id: 'mob-41-daily-assignment-entry',
    title: 'Дневные задания на телефоне · MOB-41',
    kind: 'design',
    entry: 'mob41.html',
    pages: [
      { path: 'a', title: 'А · Мои задания', width: 900, height: 900 },
      { path: 'b', title: 'Б · Список смен', width: 900, height: 900 },
      { path: 'c', title: 'В · Из черновика', width: 900, height: 900 },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-41-daily-assignment-entry/design.md · D4',
  },
  {
    id: 'core-nomenclature-groups',
    title: 'Локальные группы номенклатуры',
    kind: 'design',
    entry: 'nomenclature-groups.html',
    pages: [
      { path: 'a', title: 'А · Дерево в правом листе', width: 1440, height: 900 },
      { path: 'b', title: 'Б · Постоянное дерево рядом с каталогом', width: 1440, height: 900 },
      { path: 'c', title: 'В · Отдельный режим управления деревом', width: 1440, height: 900 },
    ],
    aliases: [],
    reference: 'openspec/changes/core-nomenclature-groups/design.md · D4',
  },
  {
    id: 'onec-04-nomenclature-desk',
    title: 'Сопоставление с 1С · Onec-04',
    kind: 'design',
    entry: 'onec04.html',
    pages: [
      { path: 'a', title: 'А · Окно из номенклатуры', width: 1440 },
      { path: 'b', title: 'Б · Список и детали', width: 1440 },
      { path: 'c', title: 'В · Таблица и боковой лист', width: 1440 },
    ],
    aliases: [],
    reference: 'openspec/changes/archive/2026-12-07-onec-04-nomenclature-desk/design.md',
  },
  {
    id: 'work-62-daily-assignment-web',
    title: 'Дневные задания · Work-62',
    kind: 'design',
    entry: 'work62.html',
    pages: [
      { path: 'a', title: 'А · Таблица дня', width: 1440 },
      { path: 'b', title: 'Б · Список и детали', width: 1440 },
      { path: 'c', title: 'В · Карточки сотрудников', width: 1440 },
    ],
    aliases: [],
    reference: 'openspec/changes/archive/2026-12-06-work-62-daily-assignment-web/design.md',
  },
  {
    id: 'plan-30-plan-item-force-delete',
    title: 'Удаление позиций перечня · Plan-30',
    kind: 'design',
    entry: 'plan30.html',
    pages: [
      { path: 'a', title: 'А · Отдельное окно' },
      { path: 'b', title: 'Б · Боковая панель' },
      { path: 'c', title: 'В · Рядом с отказом' },
    ],
    aliases: [],
    reference: 'openspec/changes/plan-30-plan-item-force-delete/design.md',
  },
  {
    id: 'mob-08-1-device-replacement',
    title: 'Замена допуска устройства · MOB-08.1',
    kind: 'design',
    entry: 'mob081.html',
    pages: [
      { path: 'a', title: 'А · Назначения стройки' },
      { path: 'b', title: 'Б · Карточка сотрудника' },
      { path: 'c', title: 'В · Мастер в Work' },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-08-1-device-replacement/design.md · Макеты офисного действия',
  },
  {
    id: 'costs-invoice-allocation-site-summary',
    title: 'Счёт · Свёрнутая «Разноска»',
    kind: 'design',
    entry: 'invoice-allocation-summary.html',
    pages: [
      { path: 'a', title: 'А · Переносимая фраза', width: 1366, height: 650 },
      { path: 'b', title: 'Б · Две текстовые группы', width: 1366, height: 650 },
      { path: 'c', title: 'В · Список целей', width: 1366, height: 650 },
    ],
    aliases: [],
    reference: 'openspec/changes/archive/2026-11-30-costs-invoice-allocation-site-summary/design.md · D2',
  },
  {
    id: 'plan-27-estimate-vs-costs',
    title: 'План против факта материалов · П6',
    kind: 'design',
    entry: 'plan27.html',
    pages: [
      { path: 'a', title: 'А · Общая таблица', width: 1440 },
      { path: 'b', title: 'Б · Список и подробности', width: 1440 },
      { path: 'c', title: 'В · Группы отклонений', width: 1440 },
    ],
    aliases: [],
    reference: 'openspec/changes/plan-27-estimate-vs-costs/design.md · Раунд П6',
  },
  {
    id: 'mob-10-device-desk',
    title: 'Устройства сотрудника · MOB-10',
    kind: 'design',
    entry: 'mob10.html',
    pages: [
      { path: 'a', title: 'А · Карточка из назначений' },
      { path: 'b', title: 'Б · Рабочее место устройств' },
      { path: 'c', title: 'В · Устройства из сводки' },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-10-device-desk/design.md · Варианты интерфейса',
  },
  {
    id: 'work-employee-device-entry',
    title: 'Полевые устройства сотрудника',
    kind: 'design',
    entry: 'work-employee-device-entry.html',
    pages: [
      { path: 'block', title: 'А · Блок в карточке', width: 1366, height: 860 },
      { path: 'tab', title: 'Б · Вкладка', width: 1366, height: 860 },
      { path: 'panel', title: 'В · Боковая панель', width: 1366, height: 860 },
    ],
    aliases: [],
    reference: 'openspec/changes/work-employee-device-entry/design.md · D4',
  },
  duplicatePaymentMockup, paymentRequisitesMockup, workEntryMockup, workReportEditingMockup, planOffersMockup, planCalendarsMockup,
  planSchedulesMockup, planProgressMockup, workSummaryMockup, workCustomerFieldsMockup, workMaterialsMockup,
  {
    id: 'plan-estimate-mapping-04-material-workspace',
    title: 'Материалы редакции ЛСР',
    kind: 'design',
    entry: 'material-workspace.html',
    pages: [
      { path: 'a', title: 'А · Таблица с раскрытием' },
      { path: 'b', title: 'Б · Список и карточка' },
      { path: 'c', title: 'В · Полноэкранный мастер' },
    ],
    aliases: [],
    reference: 'openspec/changes/archive/2026-12-06-plan-estimate-mapping-04-material-workspace/design.md · Макеты',
  },
  {
    id: 'plan-estimate-mapping-01-work-groups',
    title: 'Группы видов работ',
    kind: 'design',
    entry: 'work-type-groups.html',
    pages: [
      { path: 'a', title: 'А · Таблица и дерево справа' },
      { path: 'b', title: 'Б · Фильтр и управление в окне' },
      { path: 'c', title: 'В · Ветки с карточкой вида' },
    ],
    aliases: [],
    reference: 'openspec/changes/archive/2026-12-07-plan-estimate-mapping-01-work-groups/design.md · Макеты',
  },
  {
    id: 'plan-estimate-mapping-02-work-assignments',
    title: 'Разноска сметной позиции на виды работ',
    kind: 'design',
    entry: 'estimate-work-assignments.html',
    pages: [
      { path: 'a', title: 'А · Список и карточка' },
      { path: 'b', title: 'Б · Таблица назначений' },
      { path: 'c', title: 'В · Пошаговая разноска' },
    ],
    aliases: [],
    reference: 'openspec/changes/plan-estimate-mapping-02-work-assignments/design.md · Макеты',
  },
  {
    id: 'plan-estimate-row-assignment-dialog',
    title: 'Сопоставление строки сметы',
    kind: 'design',
    entry: 'estimate-row-assignment-dialog.html',
    pages: [
      { path: 'a', title: 'А · Раскрытые назначения' },
      { path: 'b', title: 'Б · Список и редактор' },
      { path: 'c', title: 'В · Состав, объёмы, проверка' },
    ],
    aliases: [],
    reference: 'openspec/changes/plan-estimate-row-assignment-dialog/design.md · Макеты',
  },
  {
    id: 'plan-estimate-mapping-05-position-progress',
    title: 'Выполнение сметы · Разноска факта',
    kind: 'design',
    entry: 'estimate-position-progress.html',
    pages: [
      { path: 'a', title: 'А · Диалог из строки' },
      { path: 'b', title: 'Б · Секция в карточке' },
      { path: 'c', title: 'В · Очередь и детали' },
    ],
    aliases: [],
    reference: 'openspec/changes/plan-estimate-mapping-05-position-progress/design.md · Макеты',
  },
  {
    id: 'mob-05-unlisted-site',
    title: 'Привязка отчёта без стройки · MOB-05',
    kind: 'design',
    entry: 'mob05.html',
    pages: [
      { path: 'a', title: 'А · Сравнение в одном окне' },
      { path: 'b', title: 'Б · Привязка по шагам' },
      { path: 'c', title: 'В · Выбор в карточке отчёта' },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-05-unlisted-site/design.md · Макеты привязки',
  },
  {
    id: 'mob-09-photo-outbox',
    title: 'Фото к отчёту · MOB-09',
    kind: 'design',
    entry: 'mob09.html',
    pages: [
      { path: 'a', title: 'А · Снимки в строке' },
      { path: 'b', title: 'Б · Фото отдельным шагом' },
      { path: 'c', title: 'В · Карточки на экране связи' },
      { path: 'office-a', title: 'Офис А · Превью в строке' },
      { path: 'office-b', title: 'Офис Б · Фото по кнопке в строке' },
      { path: 'office-c', title: 'Офис В · Фото в отдельном разделе карточки' },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-09-photo-outbox/design.md',
  },
  {
    id: 'mob-08-background-sync',
    title: 'Связь и отправка отчётов · MOB-08',
    kind: 'design',
    entry: 'mob08.html',
    pages: [
      { path: 'a', title: 'А · Очередь на экране связи' },
      { path: 'b', title: 'Б · Проверка по шагам' },
      { path: 'c', title: 'В · Исправление в черновике' },
    ],
    aliases: [],
    reference: 'openspec/changes/archive/2026-11-30-mob-08-background-sync/design.md',
  },
  {
    id: 'mob-07-android-join',
    title: 'Подключение Android · MOB-07',
    kind: 'design',
    entry: 'mob07.html',
    pages: [
      { path: 'a', title: 'А · Подключение по шагам' },
      { path: 'b', title: 'Б · Ручной ввод сразу' },
      { path: 'c', title: 'В · Сначала профиль' },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-07-android-join/design.md',
  },
  {
    id: 'mob-06-offline-entry',
    title: 'Мои отчёты · Полевой ввод MOB-06',
    kind: 'design',
    entry: 'mob06.html',
    pages: [
      { path: 'a', title: 'А · Карточка отчёта', width: 1024 },
      { path: 'b', title: 'Б · Поиск в отчёте', width: 1024 },
      { path: 'c', title: 'В · Ввод по шагам', width: 1024 },
    ],
    aliases: [],
    reference: 'openspec/changes/mob-06-offline-entry/design.md · Варианты для выбора',
  },
  {
    id: 'work-27-actual-works-contract',
    title: 'Сверка бригад · Публикация факта',
    kind: 'design',
    entry: 'work27.html',
    pages: [
      { path: 'a', title: 'А · Статус в шапке группы' },
      { path: 'b', title: 'Б · Сводка над строками' },
      { path: 'c', title: 'В · Раскрываемые подробности' },
    ],
    aliases: [],
    reference: 'openspec/changes/work-27-actual-works-contract/design.md',
  },
  {
    id: 'work-28-estimate-vs-actual',
    title: 'Трудозатраты и выработка · Р6',
    kind: 'design',
    entry: 'work28.html',
    pages: [
      { path: 'a', title: 'А · Сводка в строке', width: 1440 },
      { path: 'b', title: 'Б · Панель подробностей', width: 1440 },
      { path: 'c', title: 'В · Раскрытие на месте', width: 1440 },
    ],
    aliases: [],
    reference: 'openspec/changes/work-28-estimate-vs-actual/design.md · Раунд Р6',
  },
  {
    id: 'plan-26-purchase-requests',
    title: 'Заявки на закупку · П6',
    kind: 'design',
    entry: 'plan26.html',
    pages: [
      { path: 'a', title: 'А · Реестр и карточка', width: 1440 },
      { path: 'b', title: 'Б · По стройкам', width: 1440 },
      { path: 'c', title: 'В · Очередь по статусам', width: 1440 },
    ],
    aliases: [],
    reference: 'openspec/changes/archive/2026-11-27-plan-26-purchase-requests/design.md · Раунд П6',
  },
  {
    id: 'work-31-autosubmit-required-missing',
    title: 'Приёмка · Место и материалы после автоподачи',
    kind: 'design',
    entry: 'work31.html',
    pages: [
      { path: 'a', title: 'А · Пометка и список в карточке', width: 1280 },
      { path: 'b', title: 'Б · Очередь и панель отчёта', width: 1280 },
      { path: 'c', title: 'В · Пропуски в строках', width: 1280 },
    ],
    aliases: [],
    reference: 'openspec/changes/work-31-autosubmit-required-missing/design.md · Варианты интерфейса',
  },
  {
    id: 'work-32-closed-report-correction-ui',
    title: 'Исправление закрытого отчёта · Work-32',
    kind: 'design',
    entry: 'work32.html',
    pages: [
      { path: 'a', title: 'А · Правка в карточке', width: 1280 },
      { path: 'b', title: 'Б · Боковая панель', width: 1280 },
      { path: 'c', title: 'В · По шагам', width: 1280 },
    ],
    aliases: [],
    reference: 'openspec/changes/work-32-closed-report-correction-ui/design.md · D5',
  },
] satisfies LiveMockup[];
