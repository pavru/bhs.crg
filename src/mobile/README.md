# BHS.CRG для Android

Для сборки нужны JDK 17 и Android SDK Platform 36. Путь к SDK задаётся через
`ANDROID_HOME` или `sdk.dir` в локальном `local.properties`.

[Подпись, выпуск, установка и регистрация разработчика](RELEASE.md).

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
adb -s SERIAL shell am force-stop biz.bimhouse.crg.fieldapp
adb -s SERIAL shell am instrument -w -e class ru.bimhouse.crg.field.entry.OfflineEntryUiTest -e afterProcessRestart true biz.bimhouse.crg.fieldapp.test/androidx.test.runner.AndroidJUnitRunner
```

Для PowerShell установите `$env:ANDROID_SERIAL` и заключите аргумент `-P…=true` в кавычки.
Отдельный запуск после остановки процесса проверяет уже сохранённые отчёты и очередь.

## Внепроектный отчёт WORK-65

В Field откройте **Задания → Внепроектные задания** и укажите дату начала смены и смену.
Факт переносится из карточки. Самостоятельную работу можно ввести через
**Отчёты → Внепроектные отчёты**. Форма предлагает работу из справочника со штатной
единицей и необязательным объёмом или свободное описание. Часы указываются за смену.

Незавершённый ввод восстанавливается на телефоне отдельно для каждой смены.
Чтобы вернуться к сохранённому отчёту, выберите **Отменить ввод**.
Кнопка **Сохранить** записывает отчёт, а **Подать** ставит подачу в очередь.
В **Связи** отображается результат доставки. Если отчёт изменился в вебе во время исправления,
выберите в карточке **Перечитать и сравнить**, сверьте значения и сохраните выбранный состав.
Та же сверка доступна, когда в вебе уже создали отчёт за эту смену. Проверьте часы и строки
обоих отчётов перед отправкой. Если в вебе очистили часы или удалили работу, нужную для подачи,
их можно восстановить с телефона. Незавершённый ввод после сверки остаётся в форме.
Чтобы отправить его, нажмите **Сохранить** отдельно.

Если в офисе у отчёта изменили дату или смену, проверьте состав и часы в окне сверки.
Команда **Создать на исходную смену** отправит отдельный отчёт с сохранёнными данными
и сохранит отложенную подачу. Перенесённый отчёт останется без изменений.
Незавершённые правки останутся в форме до следующего сохранения.

Если сервер отклонил работу, исправьте её и нажмите **Сохранить**.
Field доставит исправление перед отложенной подачей.

Если подтверждение получено до отмены задания, сохранённый факт можно доставить при
действующем допуске и открытом периоде. Ошибка доставки сохраняет исходный ввод.

Для сквозной проверки укажите пустой каталог в `BHS_WORK65_STAND` и отдельное имя базы
с префиксом `bhs_crg_` в `BHS_TEST_DB`, затем запустите `Work65LocalStandTests`.
Тест запишет локальный `fixtures.json`. Запустите Vite с адресом `address` из файла как
`API_TARGET`, задайте веб-адрес в `SMOKE_BASE` и путь к файлу в `BHS_WORK65_FIXTURE`.
Сценарий `src/client/e2e/work65-live.mjs` принимает этапы `issue`, `cancel` и `accept`.
Для Android перенаправьте порт `address` через `adb reverse`. Передайте Base64 UTF-8 файла
как `-e work65Fixture VALUE` классу `RealNonProjectExchangeTest`. Выполните по порядку
`issue`, Android с `-e work65Phase stage`, `cancel`, остановку процесса Android,
Android с `-e work65Phase resume`, затем `accept`. Файл `stop` останавливает временный хост.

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

## Приёмка доставки фото MOB-09

`FieldPhotoOutboxTest` проверяет Room, EXIF и локальный файл после постоянного отказа.
`RealFieldPhotoDeliveryTest` использует внешний nginx с TLS, настоящий сервер Work,
отдельную PostgreSQL и бакет Garage. Оба теста запускаются на физическом устройстве
из APK приложения и инструментальных тестов одной сборки.

Для `Mob09LiveStandTests` задайте `BHS_MOB09_STAND` с пустым каталогом, уникальный
`BHS_TEST_DB` и `BHS_MOB09_GARAGE_ENDPOINT`, `BHS_MOB09_GARAGE_BUCKET` (бакет с префиксом
`mob09-`), `BHS_MOB09_GARAGE_KEY`, `BHS_MOB09_GARAGE_SECRET`. Тест записывает порт API
в `api-port`. Настройте внешний nginx по `deploy/field-proxy.conf.example` с TLS перед
этим API и запишите в `nginx` адрес `https://…` и Base64 от SHA-256 открытого ключа TLS,
через пробел. Для проверки Android создайте в этом же каталоге файл `mobile` до старта
теста. `mobile-fixture.json` содержит одноразовое приглашение, его хранят только локально.

Передайте содержимое `mobile-fixture.json` в Base64 от UTF-8 в аргументе
`-e mob09Fixture VALUE` для `ru.bimhouse.crg.field.entry.RealFieldPhotoDeliveryTest`.
Запустите сначала с `-e mob09Phase stage`, затем остановите приложение командой
`adb shell am force-stop biz.bimhouse.crg.fieldapp`. Создайте файл `bind` в каталоге стенда
и после появления `bound` запустите тот же тест с `-e mob09Phase resume`. Файл `delivered`
запускает финальный замер на сервере. Результат появляется в `verified`.
