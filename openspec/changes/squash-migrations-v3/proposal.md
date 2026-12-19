# Proposal

## Why

Репозиторий несёт ~247 тыс. строк сгенерированного EF-кода миграций (206 файлов Designer/Snapshot в четырёх наборах). История, предшествующая тегу `v3.0.0` (ядро — 114 миграций, costs — 37, plan — 17, work — 21), больше не служит инкрементальной: продакш — единственная установка на `v3.0.0`, а схема этого момента может нести одна базовая миграция на контекст. Свёртка уменьшает шум репозитория (поиск, обход агентами, ревью) и ускоряет создание тестовых БД (каждая поднимает одну миграцию вместо десятков), не меняя ни схемы, ни пути обновления продакшна.

## What Changes

- Заменить набор миграций, предшествующий тегу `v3.0.0`, на по одной базовой миграции на контекст (4 baseline: ядро `AppDbContext`, `CostsDbContext`, `PlanDbContext`, `WorkDbContext`), сгенерированных из модели на теге `v3.0.0`.
- Удалить файлы миграций до `v3.0.0` (189 миграций + их Designer-файлы); миграции после `v3.0.0` (ядро — 6, plan — 4, work — 6, costs — 0) остаются без изменений: путь обновления продакшна с `3.0.0` сохраняется инкрементальным.
- Аудит рукописного SQL и данных в сворачиваемых миграциях (ядро — 30, costs — 6, plan — 1, work — 5 содержат `ExecuteSql`/`Sql`/обновления данных): переносы данных на пустой таблице — no-op и в baseline не нужны; посевы, нужные чистой установке, воспроизвести в baseline вручную.
- Починить тесты, привязанные к конкретным файлам/ID сворачиваемых миграций (подтверждено пять файлов): `CoreOwnedTypesMigrationTests` (читает `20260922043724_TypeModuleOwner.cs` по пути), `ModuleRawSqlTests` (словарь `Deliberate` — перенаправить на baseline или очистить по результату аудита 1.2), `PlanOfferAuditMaintenanceTests` (`MigrateAsync("20261129013144_InstanceIdentity")` + сверка `20261130000000_PlanOfferAuditRollbackBarrier`), `WorkOnlyHostTests` (`EndsWith`-утверждения по `_Initial`, `_ReportVersions`, `_DeviceSessions`, `_UnlistedReports`), `PlanOnlyHostTests` (`EndsWith("_Initial")`).
- Задокументировать однократную операцию: пометка baseline применённой в `__EFMigrationsHistory` четырёх схем (продакш, дев-стенд) — в `docs/DEV_NOTES.md`.
- Без изменения API, схемы и наблюдаемого поведения.

## Capabilities

### New Capabilities

(нет)

### Modified Capabilities

(нет — чистый рефакторинг сгенерированных файлов и внутренняя процедура; поведение системы не меняется, поэтому change объявляет `skip_specs: true` в `.openspec.yaml`.)

## Impact

- `src/server/BHS.CRG.Infrastructure/Migrations`, `src/server/BHS.CRG.Modules.{Costs,Plan,Work}/Migrations`: удаление ~189 файлов миграций до `v3.0.0` (+ Designer-файлы), добавление 4 baseline-файлов. Сгенерированные удаления и добавления — отдельные от рукописного кода; рукописная правка — 5 тестовых файлов и документация.
- `src/server/BHS.CRG.Tests`: `CoreOwnedTypesMigrationTests` (переписать по его же docstring или удалить), `ModuleRawSqlTests` (словарь `Deliberate` — удалить или перенаправить на baseline по аудиту 1.2), `PlanOfferAuditMaintenanceTests` (якорь миграции до 3.0.0), `WorkOnlyHostTests` и `PlanOnlyHostTests` (утверждения по именам сворачиваемых миграций).
- `deploy/update-rollback.tests.sh`: синтетические имена миграций в фикстурах (`20261123202931_DataSetRecognitionRevision`, `20261125000000_WorkContentRollbackBarrier`, `20261130000000_PlanOfferAuditRollbackBarrier`) не зависят от реальных файлов и не сломаются, но после свёртки ссылаются на отсутствующие в сборках ID — обновить или пометить как произвольные строки.
- `docs/DEV_NOTES.md` (процедура свёртки и пометки продакшна), возможно `docs/DEPLOYMENT.md`.
- База продакшна и дев-стенда: однократная ручная вставка строки baseline в `__EFMigrationsHistory` четырёх схем (`public`, `costs`, `plan`, `work`) в окне обновления.
- `deploy/update.sh` и спецификация `deployment-rollback` не меняются: журнал миграций продакшна продолжит содержать строки прежних миграций (EF игнорирует неизвестные ему записи), формат `^[0-9]+_[A-Za-z0-9_]+$` baseline соблюдает.
- Версию приложения (`<Version>`) не трогаем — её поднимает CI после слияния.