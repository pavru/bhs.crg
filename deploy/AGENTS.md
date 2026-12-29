# Правила deploy

## Команды разработки

Из корня репозитория:

```bash
docker compose up -d && docker compose wait garage-init
bash deploy/update.tests.sh
bash deploy/converter.tests.sh
bash scripts/get-version.sh
bash scripts/unbumped-merges.sh
bash scripts/bump-version.tests.sh
```

Инфраструктура стенда работает в контейнерах. Для PostgreSQL указывай `127.0.0.1:5433`: на 5432
может слушать нативная служба, а `localhost` уходит на IPv6 и замедляет подключение.
`docker compose wait garage-init` подтверждает успешную инициализацию Garage после `up -d`.
Тесты скрипта обновления работают без Docker и сети. Для проверки конвертера нужны Docker, сеть и
`pdftotext`. `unbumped-merges.sh` выводит слияния, за которые ещё требуется повышение версии. Подробности — [DEV_NOTES, «Дев-стенд»](../docs/DEV_NOTES.md#дев-стенд-база-в-контейнере-порт-5433-и-адрес-127001).

## Стенды

**HTTPS** — `https://localhost/`: перед API (`:5000`) и дев-сервером клиента (`:5173`) стоит nginx из
того же `docker compose` (issue #940). Без защищённого контекста камера, геолокация, service worker и
установка как приложение недоступны вовсе, а заголовков `X-Forwarded-*` без этого nginx на стенде не
бывает — логику за обратным прокси проверяют только через `https://localhost/`. ⚠️ **API и клиент обязаны слушать не только петлю**:
контейнер приходит к ним с адреса шлюза. Поэтому Kestrel — на `http://+:5000`, vite — с `--host`;
запущенные иначе дают 502, похожий на поломку приложения. Сертификат и телефон —
[DEV_NOTES](../docs/DEV_NOTES.md#стенд-по-https-сертификат-и-доступ-с-телефона).

## Поставка

- `deploy/` — Docker Compose на весь стек + Dockerfile'ы и `.env.example`. api и web — образы из GHCR
  (`APP_VERSION` в `.env`), выпуск — ручной запуск workflow `Release`. Установка —
  `deploy/install.sh` (с нуля, вплоть до первого администратора; в каталоге с `.env` отказывается),
  обновление — `deploy/update.sh`; логика обоих покрыта `*.tests.sh`. Образ `api` включает Typst CLI.
- ⚠️ Сборка сервера в **Release** требует ключ лицензии Six Labors (ImageSharp 4.x): в CI — секрет
  `SIXLABORS_LICENSE_KEY`, локально — `sixlabors.lic` в корне; Debug собирается без него.
- **Garage**: порт **3900**, ключи — `GK`+24 hex; без применённой раскладки отвечает отказом на всё —
  инициализирует идемпотентный `garage-init`. **Версия Garage записана в трёх местах** (поставка,
  дев-стенд, `FROM` в `Dockerfile.garage-init`) — сверяет сторож в CI.
- **Конвертер `converter`** (Gotenberg + LibreOffice): сеть внутренняя, порт на хост не публикуется —
  на дев-стенде API ходит к нему через nginx, `http://127.0.0.1:3910` (`OfficeConverter:BaseUrl`).
  Сервис объявлен **дважды** (поставка и дев-стенд), каждая строка настройки найдена пробой и без неё
  ломается молча, с кодом 200; сверяет `deploy/converter.tests.sh`.

📄 [DEV_NOTES, «Поставка»](../docs/DEV_NOTES.md#поставка-прибитые-версии-переход-на-garage-dependabot).
