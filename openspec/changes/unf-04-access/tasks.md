# Общие права на операции и границы справочников

[ТЗ, редакция № 5](../../../docs/tz/11-синхронизация-справочников-с-1с.md) · [Общая архитектура](../unf-00-epic/design.md) · [Решения](design.md)

[ONEC-18] [ONEC-23] [ONEC-Q5] [ONEC-30] [ONEC-31]

## 0. Условия старта

- [ ] 0.1 [AUTH-8] [AUTH-9] [CORE-37] Проверить зависимости по карте. Можно начинать после принятия плана. Зафиксировать исходный коммит master и результаты проверки предпосылок.

## 1. PR 1. Операции и защита прежних путей

- [ ] 1.1 [AUTH-8] [AUTH-9] [CORE-37] Объявить в CorePermissions права по таблице ONEC-23, включая core.units.edit и зависимости. Убедиться, что суммарные права двух ролей и явный отзыв работают на сервере.
- [ ] 1.2 [AUTH-8] [AUTH-9] [CORE-37] Ограничить прежние назначения номенклатурой и закрыть скрытые цели в JobAccess, API и действиях оператора. Прогнать перепись ворот и тест после обновления старой базы.
- [ ] 1.3 [AUTH-8] [AUTH-9] [CORE-37] Зафиксировать матрицу в ADMIN_GUIDE, проверить доступ ядра с выключенным Costs и отсутствие закрытых итогов в уведомлениях и MCP.

Перед общей верификацией пройти сценарии 11.5.1, 11.5.3 из [матрицы](../unf-00-epic/coverage.md). Записать наблюдаемый результат по каждому пункту.

## 2. Верификация

- [ ] 2.1 [AUTH-8] [AUTH-9] [CORE-37] В src/server выполнить `dotnet test BHS.CRG.Tests/BHS.CRG.Tests.csproj --filter "Onec|Permission|EndpointGateInventory|NotificationAudience|ModuleBoundary"` и `dotnet test BHS.CRG.Tests/BHS.CRG.Tests.csproj --filter FileSizeRatchet`. Зафиксировать результаты и причины пропусков.
- [ ] 2.2 [UI-82] В src/client выполнить `npx tsc -b`, `npm run ui:ratchet`, `npm test` и `npm run lint:ratchet`. Для изменённых путей проверить браузерные сценарии и отсутствие новых нарушений.
- [ ] 2.3 [STG-14.2] Выполнить `openspec validate unf-04-access --strict --no-interactive` и `openspec validate --all --strict --no-interactive`. Сверить реализованные требования с дельтами и приложить протокол приёмки.
