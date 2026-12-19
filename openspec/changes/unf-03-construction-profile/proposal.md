# Единственный обязательный профиль стройки

## Why

ConstructionHandlers создаёт стройку без профиля, а LevelProfileService подбирает его при чтении. До записи ключей нужен однозначный владелец полей проекта.

[ТЗ, редакция № 5](../../../docs/tz/11-синхронизация-справочников-с-1с.md) · [Общая архитектура](../unf-00-epic/design.md)

## What Changes

- **BREAKING** Создавать стройку и единственный профиль вместе, переносить старые профили и восстанавливать ссылки полной копии.
- Сохранить имя в Construction, старую внешнюю пару, адрес и путь к профилю в шаблонах.

[CORE-5.1] [CORE-30.2] [TYPE-7.1] [ONEC-4] [ONEC-5] [ONEC-7] [ONEC-Q2] [ONEC-32]

## Capabilities

### New Capabilities

Все требования относятся к существующим областям.

### Modified Capabilities

- `core` — правила ядра в части «Единственный обязательный профиль стройки».
- `types-and-tags` — системные типы и функциональные тэги.

## Поставка

Размеры PR, проверки и предшественники описаны в [графе этой работы](tasks.md#граф-pr-и-приёмки). Зависимости от других changes определяет [карта УНФ](../../roadmap/unf.md#зависимости).

## Impact

ConstructionHandlers, LevelProfileService, CommonDataHandlers, ScopeCascade, ModuleConstructionsPort, BackupService и мастер перехода.

Условия старта — `unf-02-system-catalogs`.
