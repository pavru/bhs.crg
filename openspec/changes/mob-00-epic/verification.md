# Верификация этапа 5 · 5 декабря 2026

Проверенная база — [master `3c21a9da8130ffbee9946c90ee60500a3b3733a6`](https://github.com/pavru/bhs.crg/commit/3c21a9da8130ffbee9946c90ee60500a3b3733a6), версия **2.143.24**. Выпуск собран с `9fa0d83980de80124d88544a28f23e25efd8e76d`. Между ним и проверенной базой изменился только OpenSpec. Область проверки определяют [ТЗ Android][tz], [ТЗ Work][work-tz], [порядок этапов][stg] и [критерий окончания эпика](design.md#критерий-окончания).

## 5.1. Сквозная приёмка

| Сборка клиента, сервер и стенд | Что подтверждено и где проверено | Предел доказательства |
|---|---|---|
| `ru.bimhouse.crg.field`, локальные APK 2.143.9/10/11 (2143009/10/11), общий временный сертификат. SM-S711B, Android 16, и SM-T865, Android 12. API 2.143.10, отдельные PostgreSQL и Garage, HTTPS с закреплённым ключом. | Установку 2.143.9 и обновление до 2.143.10 проверили на обоих устройствах через ADB. В сквозном прогоне каждое устройство погасило приглашение и ввело ночную смену с двумя JPEG без маршрута к API. После записи сервером прокси не передал ответ клиенту. Перед обновлением до 2.143.11 на сервере был один черновик на устройство, на устройстве четыре ожидающих действия. Обновление сохранило запрос и хэши снимков. Повтор дал один отчёт и два оригинала с превью на устройство. Менеджер вернул каждый отчёт с комментарием, устройство исправило 8 часов на 9 и повторно подало тот же отчёт. Журнал подтвердил подачу, возврат и повторную подачу. JVM 23/23, инструментальные проверки 24/24 на каждом устройстве. [Протокол #2210][p2210] | Чистая установка была через ADB после удаления тестового приложения. Временная подпись и прежний пакет. В опубликованном протоколе нет отзыва и досылки после отзыва, также не названа конфигурация Plan/Costs. |
| `biz.bimhouse.crg.field`, 2.143.20 → 2.143.22 (2143020 → 2143022) на телефоне и планшете, 2.143.22 → 2.143.23 (2143022 → 2143023) на контрольном телефоне. Производственная подпись, внешнее HTTPS, внутреннее HTTPS с закреплённым ключом. Версии API по переходам не указаны. | Планшет отправил сохранённый отчёт с фото. Телефон после второго обновления доставил тот же черновик и одно фото. При переходе между внутренним и публичным HTTPS сохранена очередь того же сотрудника. Владелец подтвердил хранение и восстановление ключа. Локальный 2.143.23 совпал по SHA-256 с опубликованным APK. [#2233][p2233], [#2234][p2234] | Пакет Limited, со своим каталогом данных. Полный сценарий с потерей ответа и возвратом в этих PR опирается на #2210. |
| `biz.bimhouse.crg.fieldapp`, локальный 2.143.23 (2143023), производственная подпись, Full distribution. SM-S711B и SM-T865 через ADB, ещё один телефон по подтверждению владельца. HTTPS-стенд, версия API не приведена. | APK проверили с `aapt`, `apksigner` и `zipalign`. Сертификат сверили с регистрацией. На SM-S711B HTTPS-приглашение открыло новый пакет, привязка и получение серверных отчётов прошли. [#2235][p2235] | Подтверждает новую установку текущего пакета и подключение на указанном телефоне. Установка 2.143.23 из [публичного Release][old-release] поставила бы другой пакет. |
| `biz.bimhouse.crg.fieldapp`, локальные 2.143.23 → 2.143.24 (2143023 → 2143024), один производственный сертификат. Модель устройства, версия API и TLS в записи результата не указаны. | Владелец подтвердил обновление с сохранением офлайн-очереди и доставку отчёта с фото. [Архив MOB-11][mob11] | Результат относится к локальной паре APK. Хэш локальной 2.143.24, ночная смена, потеря ответа после записи, возврат, повторная подача и отзыв в записи этого прогона не указаны. |
| `biz.bimhouse.crg.fieldapp`, **опубликованный** 2.143.24 (2143024), minSdk 26, targetSdk 36. Web-образ выпуска `ghcr.io/pavru/bhs.crg-web@sha256:0225d17de4033e4c274f25bd1b2b9864239a4dc9c8a51fb6fd0739c26805ed2c`. | Успешный Release с производственной подписью и проверкой /m/ в nginx. Протокол архива подтверждает одинаковые байты при загрузке из обоих каналов. В этой проверке APK скачан из Release, а его копия извлечена из опубликованного web-образа. Совпали SHA-256, подписи v2/v3 и отпечаток подписанта. [Выпуск][release], [задание Release][release-run], [архив MOB-11][mob11] | Проверка поставки и подписанта. Она не устанавливает APK на устройство и не свидетельствует о развёртывании релиза на конкретном экземпляре заказчика. |
| Серверная регрессия отзыва на коде 2.143.24. Клиент — тестовые HTTP-запросы, без APK и Android-устройства. | [FieldDeviceSessionTests][device-tests] проверяет отзыв при замене, увольнении и утере. Ограниченная досылка после плановой замены применяется только в пределах допуска, допустимой даты и срока. Утеря и увольнение закрывают досылку. [FieldPhotoOutboxTests][photo-tests] дополняет покрытие области фото после передачи допуска. | Это серверная проверка договоров. Протокола отказа досылки через опубликованный APK на устройстве пока нет. |

Контрольные суммы APK (SHA-256):

- Тестовые 2.143.9/10/11: `586a5ca76ec195bd9ac3efbda955cd83d95c8e3e6cb44dbb88177119e2a29a4f`, `746470afd0328a7ce1714d1aded28b1193f583b0fb58fc8e7f57b29ffed225d2`, `95a8d1d5fe4e5e4c9d962691e409d38aa1d11fb983a2d62f63c9a0a2800e96d3`. Временный сертификат `e9acfea24d4a0a2b8e647e3ddbc11c19364e2a5af7a1a614ada0d6f60632ed28`. [#2210][p2210]
- Прежний пакет, опубликованный 2.143.23: `f5504bb439652824a5ce6452f6872ad0b815eab128a9e5cee800c21178102a39`. Текущий пакет, локальный 2.143.23: `ba7e685de1963d4c958bc98858890775e74806c9f0b5eef6425c7c70ee3d74ba`. [#2234][p2234], [#2235][p2235]
- Опубликованный 2.143.24: `3e9db8ddd54bd0cf7aa9faecbcaa35015d101f31497159e53d97a108e94f3c3d`. SHA-256 производственного сертификата `0f0176c2daf93406043461c39a14cdd9199291b06de2236eed3def5f37b5ca37`. [Ассеты выпуска][release]

Gradle вычисляет `versionCode` из версии сервера в дереве исходников. Android изолирует Room и локальные файлы по `applicationId`, поэтому переход между тремя пакетами требует отдельной установки и нового приглашения. Прежняя очередь остаётся в прежнем приложении. Общая подпись разрешает обновление внутри пакета с возрастающим номером. Правило подтверждено [Gradle][gradle], [процедурой выпуска][release-guide] и [workflow][release-yml].

### Дополнительные прогоны на текущем пакете

Клиент `biz.bimhouse.crg.fieldapp` с производственным сертификатом и хэшами выше. Серверные сборки API и Work 2.143.24 с проверенного дерева и отдельные PostgreSQL 18.7. Kestrel запущен через тестовый хост, поэтому `/api/version` на нём показывает версию процесса тестов. Версия 2.143.24 сверена по метаданным DLL API и Work. Использованы синтетические сотрудники, стройки и JPEG, внутренний HTTPS с закреплённым ключом и отдельный USB-маршрут ADB. На офлайн-этапе убран только маршрут до API. Счётчик файлов взят из реестра тестового хранилища, проверка Garage описана отдельно в #2210.

| Стенд и устройство | Результат |
|---|---|
| Work, чистый Android 15/API 35 (эмулятор), локальная 2.143.23 (2143023) → опубликованная 2.143.24 (2143024) | Чистая установка и подключение по приглашению. При недоступном API в очередь поставлена ночная смена с двумя JPEG. Прокси оборвал ответ после серверного `201`. До обновления один черновик, два объявленных фото, файлов 0. После обновления очередь показывала 1 отчёт и 2 фото. Сервер вернул `200` при повторе запроса с тем же SHA-256 `32f5c076c0b97989587560080b9de6d72aa8fc85dc085038ce62e03ee124d810`. В базе остались один поданный отчёт с ID `4d7361cc-6e20-44b0-ac67-ebfa68a85444`, два сохранённых фото, четыре файла с превью. |
| Work + Plan + Costs, физический SM-T865, Android 12, выделенный профиль, опубликованная 2.143.24 (2143024) | Чистая установка в тестовом профиле и HTTPS-приглашение. Офлайн-ночь и 2 JPEG. После оборванного `201` повтор сохранил один отчёт `cec62b80-f632-4928-bf02-671adba2799d`, два фото и четыре файла с превью. Менеджер вернул отчёт, Android показал комментарий. При повторной подаче приложение аварийно завершилось. На сервере отчёт остался возвращённым с 8 часами, хотя перед нажатием на планшете было 9. Перезапуск повторил сбой. |
| Work, отдельный прогон на Android 15/API 35 (эмулятор), опубликованная 2.143.24 (2143024) | Менеджер вернул отчёт `45480449-a185-424e-9546-1175f1c24091`. Приложение приняло комментарий, после правки часов 8 → 9 сервер подтвердил правку и повторную подачу с тем же ID. В журнале по одному созданию и возврату и две подачи. Сценарий повторной подачи здесь проверен отдельным отчётом без фото. |
| Work, отдельная проверка отзыва в том же эмуляторе и на том же APK 2.143.24 | В офлайн-очередь поставлены второй, дневной отчёт и одно фото. После офисного отзыва по причине утери два запроса доставки текста получили `403 device-revoked`. Экран показал «Доступ отозван» и сохранил счётчики 1 отчёт / 1 фото. Сервер по-прежнему содержал только ранее поданный ночной отчёт, новых строк и файлов нет. Фото осталось в отдельной очереди, до запроса загрузки дело не дошло из-за отказа текста. |

Причина сбоя на Android 12 подтверждена журналом устройства. После локального перехода из «Возвращён» в «Подан» карточка форматирует дату последнего возврата. [ReturnComment][return-comment] вызывает `Instant.parse` для строки `2026-12-05T00:40:35.172697+00:00`, полученной из `updatedAt`. На SM-T865 этот вызов даёт `DateTimeParseException`. Пока повторная подача не подтверждена на Android 12, 5.1 остаётся открытой. Исправление и повторная проверка должны пройти отдельно.

План MOB-12 слит в `5ecb04396`, версия 2.143.24. В открытом PR реализации на коммите `a1713b40c` поставщик воспроизвёл прежнее исключение на эмуляторе API 31 и подтвердил исправление на Debug APK. После остановки процесса тест проверил комментарий, 9 часов, строку работы, два ID фото и ожидающую подачу. Целевые тесты на API 26 и 35 прошли по 3/3. Физический SM-T865, подписанный APK, доставка повторной подачи и содержимое JPEG с превью ждут приёмки после поставки. [План #2238](https://github.com/pavru/bhs.crg/pull/2238), [протокол реализации #2240](https://github.com/pavru/bhs.crg/pull/2240).

### Что нужно для закрытия 5.1

1. Дождаться поставки `mob-12-return-comment-time` по условию [задачи 5.1](tasks.md#5-верификация-этапа). MOB-12 исправляет разбор времени комментария и трёх чтений окна подачи с сохранением действующей политики окна. На устройстве с Android 12 зафиксировать версию, `versionCode`, SHA-256 и подпись исправленного `biz.bimhouse.crg.fieldapp`, версию API, модель устройства и режим HTTPS. Повторить путь от возврата до подтверждённой сервером подачи с тем же ID, исправленными часами и обоими фото. Проверить открытие карточки после перезапуска и отсутствие дублей. В регрессионной проверке покрыть формы времени с `+00:00` и `Z`. Цепочка обновления с двумя ожидающими фото подтверждена в эмуляторе, историческая запись владельца о физическом обновлении содержит меньше метаданных.
2. Приложить результат исправленной повторной подачи на Work с Plan/Costs. Для обеих конфигураций уже подтверждены приглашение, офлайн-ночь, потеря ответа, повтор без дубля и доставка фото. Исторический протокол #2210 не называет включённые модули. Недопустимая досылка после отзыва по причине утери проверена отдельно на текущем APK в Android 15.
3. Приложить подтверждение сохранности истории возврата по [MOB-36][mob] после повторной подачи, серверной сверки в состоянии `Submitted` и перезапуска приложения. [План MOB-13 в PR #2239](https://github.com/pavru/bhs.crg/pull/2239) описывает также новое подключение и несколько возвратов. Серверные задачи MOB-13 можно выполнять независимо от MOB-12. Физическая приёмка Android 12 требует исправления MOB-12. Для отметки 5.1 требуются слитые реализации обоих изменений, подтверждённые версии на master, слитые архивы и успешная повторная приёмка с подтверждённой сохранностью истории.

## 5.2. Архивы, история и граф

Сверены 13 строк [tasks.md](tasks.md), 13 уникальных архивов и 14 плановых вех [milestones-5.json](../../roadmap/milestones-5.json). Все дочерние change архивированы, открытых копий нет. MOB-06 содержит две вехи. Дополнительные PR подписи, регистрации и подтверждения MOB-11 относятся к одной вехе поставки. Коды реализации, повышения версии и архивы найдены в first-parent истории проверенной базы в указанном порядке.

| Строка | Change | Реализация → версия → архив |
|---|---|---|
| 1.1 | MOB-01 | #2141 `103a16ed3` → 2.142.15 `2ac07d1f` → #2145 `fa90a142` |
| 1.2 | MOB-06 | #2142 `f097d0f1` → 2.142.17 `e0ba6048` → #2148 `eb4bd039` → 2.142.19 `c76889cc` → #2151 `8e75d982` |
| 2.1 | MOB-02 | #2146 `85b5e8d7` → 2.142.18 `bc5172bb` → #2150 `37e65286` |
| 2.2 | MOB-03 | #2152 `cfc2d2c1` → 2.142.21 `e58dbae8` → #2155 `14e2a1ca` |
| 2.3 | MOB-04 | #2158 `21af096f` → 2.142.23 `aa81de5e` → #2161 `36f4a35a` |
| 2.4 | MOB-05 | #2164 `57285845` → 2.142.27 `de8bdeb4` → #2167 `470b989d` |
| 3.0 | MOB-07.1 | #2169 `d2c3b8ad` → 2.142.29 `500fffb9` → #2170 `a068c0a9` |
| 3.1 | MOB-07 | #2171 `f5b54060` → 2.142.30 `242aff55` → #2172 `1b96b9ba` |
| 3.1a | MOB-08.1 | #2178 `ddd1b1e9` → 2.142.32 `0607d265` → #2181 `99b9c6fe` |
| 3.2 | MOB-08 | #2174 `150451ec` → 2.143.3 `6418ee63` → `1e2edb0f` |
| 3.3 | MOB-09 | #2187 `cd375c88` → 2.143.5 `16798837` → #2191 `225f94b4` |
| 4.1 | MOB-10 | #2198 `fcf115b9` → 2.143.7 `5247f25b` → #2202 `ae83d245` |
| 4.2 | MOB-11 | #2210 `edebbc46` → 2.143.11 `3754f3df` → #2235 `ddccc187` → 2.143.24 `9fa0d839` → #2236 `3c21a9da` |

Архив MOB-07.1 и зафиксированная версия предшествуют слиянию MOB-07. В графе зависимость относится к возврату очереди (1.3), в архиве итоговый прогон 2.1 также явно ждёт поставщика. MOB-08.1 поставлен, повышена версия, архив слит с отметкой 3.1a до слияния MOB-08. Все три условия в графе привязаны к 1.6. Для MOB-06, PR 2, отдельно проверены код и повышение версии PR 1. Граф проверяет задачи и наличие архива, история Git подтверждает порядок поставки. [Задачи MOB-07](../archive/2026-11-30-mob-07-android-join/tasks.md), [задачи MOB-08.1](../archive/2026-11-30-mob-08-1-device-replacement/tasks.md), [задачи MOB-08](../archive/2026-11-30-mob-08-background-sync/tasks.md).

### Матрица покрытия

Метки указаны по действующему ТЗ, изменения решений — по артефактам владельца и дочерних change. Тест в таблице указывает конкретную точку проверки договора. Аппаратные результаты и ограничения приведены в 5.1.

| ТЗ | Решение и действующая спецификация | Код, тест или протокол |
|---|---|---|
| MOB-1, 3, 18, 35, WORK-4/8/10/52 | Kotlin/Compose, Room и WorkManager. Дата начала и смена — часть ключа. Известная стройка задаёт пояс, непривязанная смена использует пояс компании, её окно сохраняется при привязке. Сервер выполняет автоподачу. [mob][mob], [work][work] | [ReportWriter][writer], [UnlistedDelivery][unlisted-delivery], [общие примеры][submission-cases], `SubmissionCasesTest` на Kotlin и `SubmissionCasesTests` на сервере. Физический прогон #2210 и архив [MOB-06][mob06]. |
| MOB-2, 16, 37, WORK-5.1/49, CORE-12, TYPE-2 | Минимальная локальная выдача, только собственные отчёты, справочники с отдельными курсорами, участники и стройки по назначениям на дату. Доступность Plan/Costs различается в контракте. [field][field], [work][work] | [FieldReferences][refs], [FieldReferenceSyncTests][ref-tests]. MOB-08 1.5 проводит первую выдачу до офлайна на иной зоне. Матрицы модулей в серверных тестах и общий прогон на APK подтверждают разные уровни. |
| MOB-4/4.1, 6–8, 26, CORE-38/26/28 | Один APK, подтверждение имени из настроек оформления, ручной ввод без камеры. Возврат Room только по подтверждённым instanceId/employeeId. Переезд/продолжение сохраняет ID; независимая копия — fork; обычный импорт сохраняет ID назначения. [mob][mob], [field][field], [core][core] | [FieldJoin][join], [FieldDeviceSessionTests][device-tests], [тест идентичности и backup][identity-tests]. `JoinRestoreTest` проверяет совпадение и отказ для другой пары. [MOB-07][mob07] фиксирует живое подключение и разные экземпляры. |
| MOB-5, 19, 28–30, WORK-27/32, AUTH-8/9 | Одноразовое приглашение для сотрудника, отдельная сессия устройства, ротация refresh с окном повтора. Отзыв ограничен причиной и областью. MOB-08.1 передаёт область выбранного допуска и карту строк действующего сотрудника после утери/истечения, старые полномочия не восстанавливаются, увольнение исключено. [field][field], [auth][auth], [work][work] | [DeviceSessions][sessions], [DeviceManagementEndpoints][management], [сессии][device-tests] и [замена][replacement-tests]. [Решения MOB-08.1][mob081] фиксируют выбранный допуск, идемпотентность и аудит. [MOB-10][mob10] фиксирует карточку и наблюдение. |
| MOB-9–12 | Публичное и внутреннее HTTPS, явно подтверждённый HTTP, итоговый адрес фиксируется. Предупреждение на обеих сторонах. [mob][mob], [field][field] | [FieldConnection][connection], `InvitationTest`, `FieldHttpsTest`, `FieldHttpPolicyTest`, [MOB-07][mob07]. Реальный HTTPS со старым производственным пакетом описан в #2233. |
| MOB-13–14, AUTH-8/9, WORK-39 | Публичный периметр /api/field/ и /m/. Неизменные операции v1 и отдельный допуск устройства. Ворота модуля, права и проверка области действуют на своих уровнях. [field][field], [auth][auth], [work][work] | [FieldEndpoints][field-api], [FieldReportEndpoints][report-api], [FieldContractTests][contract-tests], [FieldDeviceSessionTests][device-tests]. [MOB-01][mob01] содержит проверку внешней публикации. |
| MOB-15–18, 21–23, WORK-28/31/44 | ID клиента, повтор changeId, версия записи, серверный курсор и два времени. Семь причин доставки, структурированный отказ. Снятое назначение на дату даёт пометку; для черновика менеджера нужна явная правка. Веб-поля остаются в записи после мобильной правки. [mob][mob], [field][field], [work][work] | [FieldReportExchangeTests][report-tests], [FieldExchange][exchange], `FieldRefusalsTest`, `RealFieldExchangeTest`; проверка журнала и повтора в #2210. |
| MOB-20, WORK-33/34/35/55 | Текст отправляется раньше фото. После подтверждения текста фото непривязанного отчёта загружаются до привязки. Привязка переносит оригинал и превью, повтор учитывает файл один раз. Backup, геометка EXIF и поворот входят в договор. [field][field], [work][work], [core][core] | [FieldPhotos][photos], [FieldPhotoOutbox][photo-outbox], [FieldPhotoOutboxTests][photo-tests], [PhotoBackupRoundTripTests][backup-tests], [PhotoPreparerTests][photo-preparer-tests]. Живой прогон непривязанного отчёта с Garage зафиксирован в [#2210][p2210], решение и интерфейс — в [MOB-09][mob09]. |
| MOB-24–26, STG-7/8 | Прямой APK — основной канал в РФ, RuStore — запасной. Владелец отвечает за подпись, восстановление и регистрацию. Каналы MOB-24 — /m/ и GitHub Release. [mob][mob], [решение зонтика](design.md#decisions), [регламент][release-guide] | [workflow][release-yml], [Gradle][gradle], [выпуск 2.143.24][release]. Результаты для устройств и запасного канала приведены отдельно. |
| MOB-27, 31–36, 33.1 и MOB-Q1…Q4 | WorkManager при запуске, возвращении связи и периодически, локальное напоминание. Свои отчёты; доставка и решение независимы. Комментарий раскрывается в отчёте. Телефон/планшет, обе ориентации; эскизы уточнены MOB-35/36. Дополнительные поля заказчика заполняются в вебе. [mob][mob], [field][field], [work][work] | [FieldReminder][reminder], [FieldCatalogMapping][mapping], `FieldScheduleTest`, `OfflineEntryUiTest`, `FieldDirectoryRegressionTest`. [MOB-06][mob06] и [MOB-08][mob08] описывают прогоны. На известной стройке монтажник сопоставляет свою работу и материал до отправки, исходный ввод остаётся в Room. |
| WORK-22/23/28/39/58, MOB-15/16/18/29 | Непривязанный отчёт видят администратор и менеджеры с общей назначенной стройкой на дату начала смены. При отсутствии пересечения — администратор. После привязки действуют правила выбранной стройки. Чужой скрытый Draft не раскрывается; Accepted после объединения возвращается на приёмку. Карта связывает исходные ID с итоговыми строками. [MOB-05][mob05], [work][work], [field][field] | [UnlistedAccess][unlisted-access], [UnlistedBindingWriter][unlisted-writer], [UnlistedReportDeliveryTests][unlisted-tests], [UnlistedReportBindingTests][binding-tests], `FieldBoundQueueTest`. Проведены отдельные проверки скрытого черновика, двух параллельных привязок, часов и карты привязки. |
| WORK-29/32/58, MOB-30 | Сводка использует последний фактический контакт, карточка отзыва показывает число и возраст очереди с моментом наблюдения. При отсутствии замера состояние остаётся неизвестным. [work][work], [field][field] | [SummaryQuery][summary-query], [DeviceDesk][device-desk], [FieldDeviceSessionTests.OfficeObservation][observation-tests] и архив [MOB-10][mob10]. |

### STG-7 и STG-8

- STG-7. Решение о прямой установке предшествовало MOB-01 и MOB-06. Фактическая производственная регистрация Full distribution и раздача достигнуты к MOB-11. По действующему расписанию Android Developers старт 30.09.2026 относится к выбранным магазинам и сертифицированным устройствам в Бразилии, Индонезии, Сингапуре и Таиланде. Расширение заявлено на 2027 год. Даты применения к РФ источник не называет. Регистрация подтверждена протоколом #2235; при этой проверке действующий статус в личной консоли повторно не снимался. [Расписание Android Developers](https://developer.android.com/developer-verification), [#2235][p2235].
- RuStore. Задача 0.1 упоминает проверку до выпуска, а актуальное решение в design предусматривает её при недоступности прямой установки. Для 5.1 и MOB-24 проверяются /m/ и GitHub Release. В открытом поиске каталога по BHS.CRG и `biz.bimhouse.crg.fieldapp` карточка не найдена. Запись об успешной загрузке в RuStore Консоль, модерации, раздаче или обновлении на устройстве отсутствует в проверенных артефактах. Готовность запасного канала остаётся неподтверждённой. При недоступности обоих согласованных способов доставки [STG-7][stg] предусматривает отдельное решение владельца по веб-варианту для публичного сертификата. [Порядок проекта][release-guide], [правила загрузки RuStore](https://www.rustore.ru/help/developers/publishing-and-verifying-apps/app-publication/new-version-app).
- STG-8. Первая нативная сборка, подписанные APK, серверные тесты, JVM-проверки и физический прогон на двух классах устройств подтверждены. Производственная сборка проверена на уровне workflow, подписанта и байтов APK. Пределы доказательств оборудования для текущего пакета перечислены в 5.1.

### Прогоны на проверенной базе

- OpenSpec CLI 2.0.0, `openspec validate --all --strict --no-interactive` — 13/13. `skip_specs: true` у зонтика принят штатно.
- `python -B -m unittest discover -s openspec/roadmap -p test_milestones.py` — 16/16.
- `python -B openspec/roadmap/build.py` — собраны карты 3–4 и 5. `node openspec/roadmap/test-browser.cjs` — PASS в Chrome. Проверены вехи OpenSpec, архивные ссылки, сохранённые даты, фильтры, переходы по условиям, раскрытие, тёмная тема и мобильная ширина.
- `dotnet test` с фильтром `FieldContractTests|FieldDeviceSessionTests|FieldReportExchangeTests|FieldReferenceSyncTests|UnlistedReportDeliveryTests|UnlistedReportBindingTests|FieldPhotoOutboxTests|PhotoBackupRoundTripTests|SubmissionCasesTests` по полному имени — 80/80, без пропусков. Использован отдельный временный PostgreSQL 18.7 на собственном порту. Прогоны полевого прокси и Android на устройствах в эти 80 проверок не входят.
- `gradlew --offline --no-daemon :app:testDebugUnitTest` — 23/23 в пяти наборах JVM-тестов, без Android-устройств.

[tz]: ../../../docs/tz/40-мобильный-клиент.md
[work-tz]: ../../../docs/tz/30-учёт-работ.md
[stg]: ../../../docs/tz/90-этапы.md
[mob]: ../../specs/mob/spec.md
[field]: ../../specs/field/spec.md
[work]: ../../specs/work/spec.md
[core]: ../../specs/core/spec.md
[auth]: ../../specs/auth/spec.md
[mob01]: ../archive/2026-11-28-mob-01-field-contract/tasks.md
[mob05]: ../archive/2026-11-29-mob-05-unlisted-site/design.md
[mob06]: ../archive/2026-11-28-mob-06-offline-entry/tasks.md
[mob07]: ../archive/2026-11-30-mob-07-android-join/tasks.md
[mob08]: ../archive/2026-11-30-mob-08-background-sync/tasks.md
[mob081]: ../archive/2026-11-30-mob-08-1-device-replacement/design.md
[mob09]: ../archive/2026-11-30-mob-09-photo-outbox/design.md
[mob10]: ../archive/2026-12-01-mob-10-device-desk/tasks.md
[mob11]: ../archive/2026-12-05-mob-11-apk-release/tasks.md#результаты-приёмки
[p2210]: https://github.com/pavru/bhs.crg/pull/2210
[p2233]: https://github.com/pavru/bhs.crg/pull/2233
[p2234]: https://github.com/pavru/bhs.crg/pull/2234
[p2235]: https://github.com/pavru/bhs.crg/pull/2235
[release]: https://github.com/pavru/bhs.crg/releases/tag/v2.143.24
[old-release]: https://github.com/pavru/bhs.crg/releases/tag/v2.143.23
[release-run]: https://github.com/pavru/bhs.crg/actions/runs/47447108189/job/145439282435
[release-guide]: ../../../src/mobile/RELEASE.md
[release-yml]: ../../../.github/workflows/release.yml
[gradle]: ../../../src/mobile/app/build.gradle.kts
[writer]: ../../../src/server/BHS.CRG.Modules.Work/Data/ReportWriter.cs
[unlisted-delivery]: ../../../src/server/BHS.CRG.Modules.Work/Unlisted/UnlistedDelivery.cs
[submission-cases]: ../../../src/server/BHS.CRG.Modules.Work/Submission/SubmissionCases.json
[refs]: ../../../src/server/BHS.CRG.Modules.Work/Devices/FieldReferences.cs
[ref-tests]: ../../../src/server/BHS.CRG.Tests/Integration/FieldReferenceSyncTests.cs
[join]: ../../../src/mobile/app/src/main/java/ru/bimhouse/crg/field/join/FieldJoin.kt
[device-tests]: ../../../src/server/BHS.CRG.Tests/Integration/FieldDeviceSessionTests.cs
[identity-tests]: ../../../src/server/BHS.CRG.Tests/Integration/FieldDeviceSessionTests.InstanceIdentityBackup.cs
[replacement-tests]: ../../../src/server/BHS.CRG.Tests/Integration/FieldDeviceSessionTests.Replacement.cs
[sessions]: ../../../src/server/BHS.CRG.Modules.Work/Devices/DeviceSessions.cs
[management]: ../../../src/server/BHS.CRG.Modules.Work/Devices/DeviceManagementEndpoints.cs
[connection]: ../../../src/mobile/app/src/main/java/ru/bimhouse/crg/field/join/FieldConnection.kt
[field-api]: ../../../src/server/BHS.CRG.Api/Endpoints/Field/FieldEndpoints.cs
[report-api]: ../../../src/server/BHS.CRG.Modules.Work/Devices/FieldReportEndpoints.cs
[contract-tests]: ../../../src/server/BHS.CRG.Tests/Integration/FieldContractTests.cs
[report-tests]: ../../../src/server/BHS.CRG.Tests/Integration/FieldReportExchangeTests.cs
[exchange]: ../../../src/mobile/app/src/main/java/ru/bimhouse/crg/field/entry/FieldExchange.kt
[photos]: ../../../src/server/BHS.CRG.Modules.Work/Photos/FieldPhotos.cs
[photo-outbox]: ../../../src/mobile/app/src/main/java/ru/bimhouse/crg/field/entry/FieldPhotoOutbox.kt
[photo-tests]: ../../../src/server/BHS.CRG.Tests/Work/FieldPhotoOutboxTests.cs
[backup-tests]: ../../../src/server/BHS.CRG.Tests/Work/PhotoBackupRoundTripTests.cs
[photo-preparer-tests]: ../../../src/server/BHS.CRG.Tests/Generation/PhotoPreparerTests.cs
[reminder]: ../../../src/mobile/app/src/main/java/ru/bimhouse/crg/field/entry/FieldReminder.kt
[return-comment]: ../../../src/mobile/app/src/main/java/ru/bimhouse/crg/field/entry/ReportPanel.kt#L127
[mapping]: ../../../src/mobile/app/src/main/java/ru/bimhouse/crg/field/entry/FieldCatalogMapping.kt
[unlisted-access]: ../../../src/server/BHS.CRG.Modules.Work/Unlisted/UnlistedAccess.cs
[unlisted-writer]: ../../../src/server/BHS.CRG.Modules.Work/Unlisted/UnlistedBindingWriter.cs
[unlisted-tests]: ../../../src/server/BHS.CRG.Tests/Integration/UnlistedReportDeliveryTests.cs
[binding-tests]: ../../../src/server/BHS.CRG.Tests/Integration/UnlistedReportBindingTests.cs
[summary-query]: ../../../src/server/BHS.CRG.Modules.Work/Summary/SummaryQuery.cs
[device-desk]: ../../../src/client/src/features/work/assignments/DeviceDesk.tsx
[observation-tests]: ../../../src/server/BHS.CRG.Tests/Integration/FieldDeviceSessionTests.OfficeObservation.cs
