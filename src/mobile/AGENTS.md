# Правила src/mobile

Полевое приложение Android на Kotlin и Compose. Код приложения в `app/src/main`, JVM-тесты в
`app/src/test`, проверки на устройстве в `app/src/androidTest`. Требуются JDK 17 и Android SDK
Platform 36. Укажи путь к SDK через `ANDROID_HOME` или `sdk.dir` в локальном `local.properties`.

## Сборка и проверки

Из `src/mobile`:

```sh
./gradlew :app:assembleDebug :app:testDebugUnitTest
./gradlew :app:connectedDebugAndroidTest
```

В Windows используй `gradlew.bat`. Instrumentation-тестам нужен подключённый Android или эмулятор,
в том числе для проверки Room. JVM-тесты читают общие JSON-примеры из `BHS.CRG.Modules.Work`.
Готовые сценарии по функциям — в [README](README.md), поля и условия синхронизации — в
[полевом протоколе](../../docs/field/README.md).

## Room и очередь

- При изменении схемы подними версию `OfflineDatabase`, добавь миграцию из предыдущей версии
  и проверь цепочку при открытии базы. Для поддерживаемых Room изменений используй `AutoMigration`. Сгенерируй новую схему в `app/schemas` и сохрани
  предыдущие. Изменение должно обновлять установленное приложение с уже накопленными данными.
- Расширь `OfflineMigrationTest` допустимым исходным состоянием и проверь после обновления
  сохранность отчётов, идентификаторов и очереди действий. Для проверки обновления используй
  тестовую базу с данными до миграции. Приёмка обновления должна сохранять локальную очередь
  и установку приложения.

## Версия и выпуск

Gradle читает `versionName` из `src/server/Directory.Build.props`. `versionCode` рассчитывается
как `MAJOR * 1_000_000 + MINOR * 1_000 + PATCH`, пределы сверяются с общими примерами
`docs/field/android-version-codes.json`. Для опубликованного исправления нужен следующий номер
и та же подпись. Выпуск выполняется по отдельному разрешению владельца. Правила подписи, проверки
APK, установки и восстановления — в [RELEASE.md](RELEASE.md).
