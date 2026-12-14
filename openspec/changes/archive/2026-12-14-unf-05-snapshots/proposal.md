# Полные снимки и изоляция отказов

## Why

У OnecSource один CurrentGenerationId на весь обмен. Нужна независимая публикация проектов, единиц и данных номенклатуры без ложного исчезновения записей.

[ТЗ, редакция № 5](../../../../docs/tz/11-синхронизация-справочников-с-1с.md) · [Общая архитектура](../../unf-00-epic/design.md)

## What Changes

- Читать полные коллекции и сохранять границы проверенных поколений и источника.
- Разделить выдачу запасов и видов работ, сохранить прежние снимки и совместимость копий при ошибках.

[CORE-39] [CORE-26] [ONEC-1] [ONEC-3] [ONEC-6] [ONEC-18] [ONEC-20] [ONEC-29]

## Capabilities

### New Capabilities

Все требования относятся к существующим областям.

### Modified Capabilities

- `core` — правила ядра в части «Полные снимки и изоляция отказов».

## Impact

OnecNomenclatureReader, OnecRefreshWorker, OnecNomenclatureQueries, BackupService.OnecNomenclature и профиль OData.

Условия старта — `unf-01-odata-contract`, `unf-04-access`.
