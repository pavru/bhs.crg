# BHS.CRG для Android

Для сборки нужны JDK 17 и Android SDK Platform 36. Путь к SDK задаётся через
`ANDROID_HOME` или `sdk.dir` в локальном `local.properties`.

Команды из `src/mobile`:

```sh
./gradlew :app:assembleDebug :app:testDebugUnitTest
./gradlew :app:connectedDebugAndroidTest
```

В Windows используйте `gradlew.bat`. Вторая команда запускает проверки Room на
подключённом устройстве или эмуляторе. JSON примеров JVM-тесты читают из проекта
`BHS.CRG.Modules.Work`. Экспорт схем Room хранится в `app/schemas`.

## Приёмка офлайн-ввода MOB-06

Debug-сборка открывает демонстрационный профиль и возвращённую ночную смену.
Сценарий Compose проверяет правку строки, поворот с открытой формой, повторную подачу,
правку объёма с сохранением варианта, новую смену без стройки и очередь Room.
Перед прогоном включите авиарежим и отключите Wi-Fi на выбранном устройстве.

```sh
ANDROID_SERIAL=SERIAL ./gradlew :app:connectedDebugAndroidTest -Pandroid.testInstrumentationRunnerArguments.requireAirplane=true
adb -s SERIAL shell am force-stop ru.bimhouse.crg.field
adb -s SERIAL shell am instrument -w -e class ru.bimhouse.crg.field.entry.OfflineEntryUiTest -e afterProcessRestart true ru.bimhouse.crg.field.test/androidx.test.runner.AndroidJUnitRunner
```

Для PowerShell установите `$env:ANDROID_SERIAL` и заключите аргумент `-P…=true` в кавычки.
Отдельный запуск после остановки процесса проверяет уже сохранённые отчёты и очередь.

## Приёмка возврата очереди MOB-07

Тест `RealInstanceJoinTest` использует рабочие `info`, `join` и метаданные Work. Он сравнивает
идентификаторы отчёта и действий Room после нового приглашения и переезда, а также изоляцию
независимой копии с тем же ID сотрудника и другого сотрудника. Доставка очереди относится к MOB-08.

Поднимите `Mob07LocalStandTests` в отдельном процессе `dotnet test` на тестовом PostgreSQL.
Задайте `BHS_TEST_PORT`, уникальный `BHS_TEST_DB` с префиксом `bhs_crg_test`,
`BHS_MOB07_STAND` с путём к выделенному каталогу и `BHS_MOB07_PFX` с абсолютным путём к
локальному тестовому PKCS#12. Создайте его командой ниже. Тест записывает `fixtures.json` и держит
серверы до появления файла `stop` в этом каталоге.

```sh
keytool -genkeypair -alias mob07-loopback -keyalg EC -groupname secp256r1 -validity 7 -dname CN=localhost -ext SAN=dns:localhost,ip:127.0.0.1 -storetype PKCS12 -keystore loopback.p12 -storepass bhs-test-only
```

Для каждого Android-устройства возьмите отдельную запись из `fixtures.json`, перенаправьте порты
её адресов на хост через `adb -s SERIAL reverse tcp:PORT tcp:PORT` и установите один и тот же
Debug APK и тестовый APK. Передайте запись как Base64 от UTF-8 JSON в аргументе инструментации
`-e mob07Fixture VALUE` для класса `ru.bimhouse.crg.field.join.RealInstanceJoinTest`.
Для `ManualLiveJoinUiTest` на чистом устройстве без камер передайте отдельное приглашение `alpha`
в аргументе `-e mob07Manual VALUE`. Коды одноразовые. После прогона создайте файл `stop` и уберите
добавленные перенаправления.

## Приёмка обмена MOB-08

`Mob08LocalStandTests` запускает отдельный Work и записывает `fixtures.json` в
`BHS_MOB08_STAND`. Для него задайте `BHS_TEST_PORT`, уникальный `BHS_TEST_DB` и
`BHS_MOB08_PFX` с локальным PKCS#12, созданным так же, как для MOB-07.
Передайте каждому Android-устройству отдельную строку файла в Base64 от UTF-8 JSON
через `-e mob08Fixture VALUE` для `ru.bimhouse.crg.field.entry.RealFieldExchangeTest`.
Адреса ведут на локальный HTTPS-порт, который подключается через `adb reverse`.
`-e mob08Airplane true` временно включает авиарежим и выключает Wi-Fi на этапе
офлайн-ввода, затем восстанавливает исходные настройки. Для остановки стенда создайте
файл `stop` в его каталоге и уберите добавленное перенаправление.
