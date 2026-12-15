#!/usr/bin/env bash
#
# Обновление установки BHS.CRG одной командой.
#
#   ./update.sh 0.146.0     — обновить на версию
#   ./update.sh --check     — есть ли выпуск новее (для cron: 0 — есть, 3 — нет)
#   ./update.sh --rollback  — вернуть прежнюю версию, пока миграции не применились
#   ./update.sh --gc        — убрать старые образы, которых текущая версия не касается
#
# Устройство скрипта подчинено одному правилу: МЕХАНИКУ он берёт на себя, а РЕШЕНИЯ оставляет
# человеку — останавливаясь с точным вопросом. «Как-нибудь слить» compose-файл или «подставить
# что-нибудь» в новую переменную опаснее, чем инструкция: инструкция хотя бы не притворяется, что
# справилась. Поэтому там, где §8 DEPLOYMENT.md описывает словами тихий отказ, здесь стоит явная
# остановка (issue #837).
#
# Порядок шагов взят из §8 и держится на том же принципе: всё, что может отказать — недоступный
# реестр, неразобранный compose, недостающая переменная, — происходит ДО первой остановки
# контейнеров. Дойдя до `up -d`, вы уже знаете, что обновление состоится.

set -euo pipefail

# Маркер проверяется процедурой установки и check_self_update.
MIGRATION_SNAPSHOT_FORMAT=2

REPO="pavru/bhs.crg"
RELEASE_URL="https://github.com/$REPO/releases/download"
SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
NEW_DIR="new"                       # сюда кладутся файлы целевой версии; сюда же человек переносит свои правки
PRISTINE="$NEW_DIR/.docker-compose.release.yml"  # нетронутый файл целевой версии — будущий эталон
# Эталон — copy того compose, который скрипт положил в прошлый раз: файл версии либо ваш, с
# перенесёнными правками. Сравнение с ним отвечает на единственный нужный вопрос — «правили ли
# файл ПОСЛЕ прошлого обновления».
RELEASE_REF="docker-compose.yml.release"
STAMP="$(date +%Y%m%d-%H%M%S)-$$"
ACTIVE_TRANSITION=".update-transition"
PENDING_TRANSITION=".update-switch"
ROLLBACK_STATE=".update-rollback"

FORCE=0            # обойти проверку фоновых задач
NO_BACKUP=0        # не снимать дамп (сняли иначе)
COMPOSE_MERGED=0   # правки в new/docker-compose.yml перенесены человеком
YES=0              # к --gc: удалять, а не только показывать
ROLLBACK=0
ABORT_ROLLBACK=0
CHECK=0
GC=0
VERIFY_MOBILE=0
ACCEPT_DEFAULTS_SEEN=0
TARGET=""
AUTOFILL=()        # новые переменные, которые скрипт впишет в .env сам (см. check_new_vars)
GENERATE=()        # ключи хранилища, которые скрипт СГЕНЕРИРУЕТ (см. generate_secrets)
# Значения этих ключей человек не выбирает: они случайные и свои для каждой установки. Список
# здесь, а не в проверке, потому что на него смотрят двое — check_new_vars (не спрашивать) и
# generate_secrets (создать).
GENERATED_KEYS=(GARAGE_KEY_ID GARAGE_SECRET GARAGE_RPC_SECRET GARAGE_ADMIN_TOKEN GARAGE_BUCKET)

# ── Разговор с человеком ────────────────────────────────────────────────────────
# Три уровня, и они не взаимозаменяемы: say — ход дела, warn — «прочтите, но идём дальше»,
# stop — «дальше решает человек». Последний всегда называет, ЧТО сделать, чтобы продолжить;
# остановка без следующего шага — это тот же тихий отказ, только громкий.
say()  { printf '%s\n' "$*"; }
warn() { printf '\n! %s\n' "$*" >&2; }
stop() { printf '\n╳ %s\n' "$*" >&2; exit 1; }
head2() { printf '\n── %s ──\n' "$*"; }

# ── Разбор аргументов ───────────────────────────────────────────────────────────
usage() {
    cat <<'USAGE'
Обновление установки BHS.CRG.

  ./update.sh ВЕРСИЯ        обновить на указанную версию (например 0.146.0)
  ./update.sh --check       есть ли выпуск новее вашего; ничего не меняет
                            (коды выхода для cron: 0 — есть, 3 — нет, 1 — спросить не удалось)
  ./update.sh --rollback    вернуть прежнюю версию (пока миграции не применились)
  ./update.sh --abort-rollback ВЕРСИЯ    прекратить откат после ручного восстановления
  ./update.sh --verify-mobile  сверить API и APK установленного выпуска
  ./update.sh --gc          показать старые образы BHS.CRG, не нужные текущей версии
                            (удалить их — тот же вызов с --yes)

Ключи (каждый — осознанный обход одной из остановок):
  --force             обновляться, несмотря на незавершённые фоновые задачи
  --no-backup         не снимать дамп базы (вы сняли копию другим способом)
  --compose-merged    ваши правки уже перенесены в new/docker-compose.yml
  --yes               к --gc: удалить показанное
  -h, --help          эта справка

Запускать из каталога, где лежат docker-compose.yml и .env (в клоне репозитория — из deploy/).
USAGE
}

while [ $# -gt 0 ]; do
    case "$1" in
        --rollback)        ROLLBACK=1 ;;
        --abort-rollback)  ABORT_ROLLBACK=1 ;;
        --check)           CHECK=1 ;;
        --gc)              GC=1 ;;
        --verify-mobile)   VERIFY_MOBILE=1 ;;
        --force)           FORCE=1 ;;
        --no-backup)       NO_BACKUP=1 ;;
        --compose-merged)  COMPOSE_MERGED=1 ;;
        --yes)             YES=1 ;;
        # Ключ пережил свою остановку: переменные с умолчаниями скрипт теперь дописывает сам
        # (check_new_vars). Не ошибка, а пустой ход — иначе сохранённая где-то команда с этим
        # ключом начала бы падать на ровном месте.
        --accept-defaults) ACCEPT_DEFAULTS_SEEN=1 ;;
        -h|--help)         usage; exit 0 ;;
        -*)                usage >&2; stop "Неизвестный ключ: $1" ;;
        *)
            [ -z "$TARGET" ] || stop "Версия указана дважды: «$TARGET» и «$1»."
            TARGET="${1#v}"   # «v0.146.0» и «0.146.0» — одно и то же
            ;;
    esac
    shift
done

[ "$ACCEPT_DEFAULTS_SEEN" -eq 0 ] || warn \
    "Ключ --accept-defaults больше ничего не делает: переменные с умолчаниями скрипт дописывает сам, а остановка осталась только там, где нужно ваше решение."

# Команды взаимно исключают друг друга. Молча предпочесть одну другой — значит сделать не то, о чём
# просили: `--check --gc` человек пишет, ожидая обе, а получил бы одну и не заметил.
[ $((CHECK + GC + ROLLBACK + ABORT_ROLLBACK + VERIFY_MOBILE)) -le 1 ] || stop "Укажите только одну команду: --check, --gc, --rollback, --abort-rollback или --verify-mobile."
if [ "$VERIFY_MOBILE" -eq 1 ]; then
    [ -z "$TARGET" ] && [ $((FORCE + NO_BACKUP + COMPOSE_MERGED)) -eq 0 ] ||
        stop "--verify-mobile проверяет установленный выпуск и не принимает ключи обновления."
fi
if [ "$CHECK" -eq 1 ] || [ "$GC" -eq 1 ]; then
    [ -z "$TARGET" ] || stop "Номер версии здесь не нужен: --check спрашивает про последний выпуск, --gc смотрит на установленную версию."
fi
[ "$YES" -eq 0 ] || [ "$GC" -eq 1 ] || stop "Ключ --yes имеет смысл только с --gc: остальные остановки требуют не согласия, а действия."

# ── Чтение .env ─────────────────────────────────────────────────────────────────
# Читаем ГРЕПОМ, а не `source .env`: в файле лежат пароли и ключи со спецсимволами, и исполнять
# его ради двух значений — лишний способ получить сюрприз (`$` в пароле, перевод строки, `rm` в
# значении). Кавычки по краям снимаем — Compose их тоже не считает частью значения.
env_get() {
    local key="$1" file="${2:-.env}" line
    [ -f "$file" ] || return 0
    line="$(grep -E "^[[:space:]]*$key[[:space:]]*=" "$file" | tail -1 || true)"
    [ -n "$line" ] || return 0
    line="${line#*=}"
    # Комментарий в конце строки Compose отбрасывает (он начинается с # после пробела) — значит и
    # мы обязаны: иначе «APP_VERSION=0.145.1  # поставили руками» превращался бы в номер версии
    # вместе с комментарием, и скрипт уходил бы за несуществующим релизом, ругаясь на его отсутствие.
    line="$(printf '%s' "$line" | sed -E 's/[[:space:]]+#.*$//; s/[[:space:]]+$//')"
    line="${line%\"}"; line="${line#\"}"
    line="${line%\'}"; line="${line#\'}"
    printf '%s' "$line"
}

env_keys() { grep -oE '^[[:space:]]*[A-Za-z_][A-Za-z0-9_]*[[:space:]]*=' "$1" | tr -d ' \t=' | sort -u; }

compose() { docker compose "$@"; }

# ⚠️ ЗАПРОС К САМОМУ СЕБЕ — НЕ ДЕЛО ПРОКСИ (issue #896). На сервере с `all_proxy=socks5://…` curl
# уважает эту переменную и для петли: опрос `http://localhost:8080/api/version` уходит в прокси,
# который в петлю сервера не попадает, и обновление ждёт готовности до самого таймаута — при
# работающей системе. Загрузки с github.com идут обычным curl: там прокси и есть путь наружу.
curl_local() { curl --noproxy '*' "$@"; }

verify_mobile() {
    compose exec -T web /usr/local/bin/verify-mobile "$1" || stop \
        "Мобильная поставка выпуска $1 не подтверждена. Проверьте согласованность образов и доступ через полевой прокси. Повторите ./update.sh --verify-mobile после исправления."
}

# ── Общий предполёт ─────────────────────────────────────────────────────────────
preflight_common() {
    command -v docker >/dev/null 2>&1 || stop "Docker не найден. Установка — Приложение А в DEPLOYMENT.md."
    docker compose version >/dev/null 2>&1 || stop \
        "Нет плагина «docker compose» (через пробел). Версия v1 (docker-compose) не годится — Приложение А."
    [ -f docker-compose.yml ] || stop \
        "В текущем каталоге нет docker-compose.yml. Запускайте из каталога установки; в клоне репозитория это deploy/."
    [ -f .env ] || stop \
        "В текущем каталоге нет .env. Запускайте из каталога установки; в клоне репозитория это deploy/."

    CURRENT="$(env_get APP_VERSION)"
    [ -n "$CURRENT" ] || stop \
        "В .env не задан APP_VERSION — непонятно, с какой версии обновляемся. Впишите текущую версию и повторите."
    WEB_PORT="$(env_get WEB_PORT)"; WEB_PORT="${WEB_PORT:-8080}"
}

# Видит ли compose эту установку. Спрашиваем ПЕРЕД обновлением, потому что отсутствие ответа даёт
# самый сбивающий с толку симптом: правка `name:` (или запуск не из того каталога) уводит все
# команды в ДРУГОЙ проект — система остаётся работать, но перестаёт быть видна, и дальше скрипт
# спотыкался бы об «service postgres is not running» на снятии дампа, ничего не объясняя (поймано
# на стенде). Для ОТКАТА этой проверки нет намеренно: после неудачного обновления контейнеры
# нередко уже остановлены — а откату они и не нужны, он возвращает файлы и поднимает заново.
check_project_visible() {
    [ -z "$(compose ps --format '{{.Name}}' 2>/dev/null | head -1)" ] || return 0
    stop "$(cat <<EOF
docker compose не видит ни одного контейнера этой установки.

Так бывает в двух случаях: запуск не из того каталога — или в docker-compose.yml менялось имя
проекта (\`name:\` в первой строке), а контейнеры подняты под прежним. Система при этом работает,
просто командам не видна. Проверьте: docker compose ps  и  docker ps
EOF
)"
}

# Мажор PostgreSQL из compose-файла: «postgres:18.6-alpine» → «18». Пусто — образа не нашлось.
# Вид хранилища, объявленного в compose-файле: minio | garage | пусто. По ОБРАЗУ, а не по имени
# сервиса: имя можно переименовать не тронув сути, а образ и есть суть.
storage_kind_of() {
    [ -f "$1" ] || return 0
    if grep -qE '^[[:space:]]*image:[[:space:]]*[^[:space:]]*minio:' "$1"; then
        printf 'minio'
    elif grep -qE '^[[:space:]]*image:[[:space:]]*dxflrs/garage:' "$1"; then
        printf 'garage'
    fi
}

# Есть ли в compose-файле конвертер офисных файлов (issue #1267). По образу — как и хранилище.
has_converter() {
    [ -f "$1" ] || return 1
    # Перед именем допустим адрес своего реестра: в закрытом контуре образ берут с зеркала.
    grep -qE '^[[:space:]]*image:[[:space:]]*([^[:space:]]*/)?gotenberg/gotenberg:' "$1"
}

# Конвертер приходит ЭТИМ обновлением: в рабочем файле его нет, в файле целевой версии — есть.
# По файлам, а не по номеру версии: номер выдаёт CI уже после слияния, и вписать его сюда заранее
# значило бы угадывать.
brings_converter() {
    if has_converter docker-compose.yml; then return 1; fi
    has_converter "$NEW_DIR/docker-compose.yml"
}

# После отката на версию без конвертера его контейнер остаётся: прежний compose о сервисе не
# знает и не трогает его, а `restart: unless-stopped` переживает перезагрузки. Убираем именно его,
# по меткам Compose, а не `--remove-orphans`: тот снёс бы и то, что оставлено нарочно.
drop_left_converter() {
    local left project
    if has_converter docker-compose.yml; then return 0; fi
    # Имя проекта спрашиваем у работающего контейнера, а не собираем: его можно переопределить.
    project="$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' \
        "$(compose ps -q api 2>/dev/null | head -1)" 2>/dev/null || true)"
    [ -n "$project" ] || return 0
    left="$(docker ps -aq --filter "label=com.docker.compose.project=$project" \
        --filter "label=com.docker.compose.service=converter" 2>/dev/null || true)"
    [ -n "$left" ] || return 0
    # shellcheck disable=SC2086 # список идентификаторов: разбиение по словам и нужно
    docker rm -f $left >/dev/null 2>&1 || true
    say "Контейнер конвертера офисных файлов убран: прежняя версия им не пользуется."
}

# Переход хранилища в этом обновлении: MinIO остаётся позади, Garage приходит на его место.
crosses_storage() {
    [ "$(storage_kind_of docker-compose.yml)" = "minio" ] || return 1
    [ "$(storage_kind_of "$NEW_DIR/docker-compose.yml")" = "garage" ] || return 1
}

pg_major_of() {
    sed -n 's|^ *image: *postgres:\([0-9][0-9]*\).*|\1|p' "$1" 2>/dev/null | head -1
}

# Сравнение версий: возвращает 0, если $1 строго больше $2.
version_gt() {
    [ "$1" != "$2" ] && [ "$(printf '%s\n%s\n' "$1" "$2" | sort -V | tail -1)" = "$1" ]
}

# Пересекает ли ЭТО обновление рубеж $1: CURRENT < $1 <= TARGET.
#
# Одной нижней границы мало, хотя выглядит она достаточной. Она отвечает на вопрос «вы были ДО
# рубежа», а спросить надо «вы через него ПРОХОДИТЕ»: с одной границей переход 0.90.0 → 0.92.0
# получал оговорки про 0.137 и 0.139 — про версии, до которых ещё идти. Оговорка не по адресу
# опаснее молчания: она приучает пропускать оговорки, включая ту единственную, которая касалась
# именно вас (issue #859).
crosses() { version_gt "$1" "$CURRENT" && ! version_gt "$1" "$TARGET"; }

# Идентификаторы замков совпадают с AdvisoryLockKeys.DatabaseStartup и DatabaseStartupWrites.
# Оба сессионных замка берём до открытия транзакции снимка. Отключение psql освобождает их.
migration_history_sql() {
    if [ "$1" = drain ]; then
        cat <<'SQL'
SET lock_timeout = '45s';
SET statement_timeout = '60s';
SELECT pg_advisory_lock(383112026) AS startup_lock \gset
SELECT pg_advisory_lock(383122026) AS writes_lock \gset
SQL
    fi
    cat <<'SQL'
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
DO $history$
BEGIN
    IF to_regclass('"__EFMigrationsHistory"') IS DISTINCT FROM
       to_regclass('public."__EFMigrationsHistory"') THEN
        RAISE EXCEPTION 'Поиск имени журнала EF ядра (search_path) не указывает на public.';
    END IF;
END
$history$;
SELECT CASE
    WHEN to_regclass(format('%I."__EFMigrationsHistory"', schema_name)) IS NULL
    THEN format('SELECT %L', schema_name || '|absent')
    ELSE format('SELECT %L; SELECT %L || "MigrationId" FROM %I."__EFMigrationsHistory" ORDER BY "MigrationId" COLLATE "C"',
                schema_name || '|present', schema_name || '|migration|', schema_name)
    END
FROM (VALUES (1, 'public'), (2, 'costs'), (3, 'plan'), (4, 'work')) AS journals(position, schema_name)
ORDER BY position
\gexec
COMMIT;
SELECT 'end';
SQL
}

# Проверяем полноту, порядок строк и уникальность идентификаторов даже у сохранённого снимка.
valid_migration_history() {
    LC_ALL=C awk -F '[|]' '
        BEGIN { split("public costs plan work", schemas, " ") }
        finished { invalid = 1; exit }
        $0 == "end" && position == 4 && core { finished = 1; next }
        NF == 2 && $1 == schemas[position + 1] && position < 4 &&
            ($2 == "present" || ($2 == "absent" && position > 0)) {
            position++; status = $2; last = ""; next
        }
        NF == 3 && position > 0 && $1 == schemas[position] && status == "present" &&
            $2 == "migration" && $3 ~ /^[0-9]+_[A-Za-z0-9_]+$/ &&
            index($3, "_") == 15 && $3 > last {
            last = $3
            if (position == 1) core = 1
            next
        }
        { invalid = 1; exit }
        END { if (!finished || invalid) exit 1 }
    '
}


compose_model() { compose "$@" config --format json; }
model_hash() { jq -cS . <<< "$1" | sha256sum | cut -d' ' -f1; }

# Compose ищет override автоматически только без -f. При чтении сохранённых
# файлов добавляем тот же слой явно; хеши эффективных моделей защищают от его правки.
compose_overrides() {
    local file
    OVERRIDE_ARGS=()
    for file in compose.override.yml compose.override.yaml docker-compose.override.yml docker-compose.override.yaml; do
        [ -f "$file" ] || continue
        [ "${#OVERRIDE_ARGS[@]}" -eq 0 ] || stop "Найдено несколько override-файлов Compose. Оставьте один используемый файл."
        OVERRIDE_ARGS=(-f "$file")
    done
}

compose_route() {
    # Для переноса обе модели действуют одновременно: даже сервис из другого
    # выпуска может объявить то же DNS-имя в общей сети.
    printf '%s\n' "$1" "${3:-null}" | jq -ers --arg service "$2" --arg peer "${4:-}" '
        def matches_host($host): ascii_downcase | rtrimstr(".") == $host;
        def standard_resolver($host):
            .network_mode == null and ((.dns // []) | length == 0) and
            ((.dns_search // []) | length == 0) and ((.dns_opt // []) | length == 0) and
            (any(.volumes[]?.target, .configs[]?.target, .secrets[]?.target;
                IN("/", "/etc", "/etc/hosts", "/etc/resolv.conf", "/etc/nsswitch.conf")) | not) and
            (any(
                ((.extra_hosts // []) |
                    if type == "object" then keys[] else .[] | split("[=:]"; "g")[0] end),
                ((.links // [])[], (.external_links // [])[] | split(":")[-1]);
                matches_host($host)) | not);
        def managed($project; $key):
            .name == ($project + "_" + $key) and (.external // false | not) and
            (.driver // "bridge") == "bridge";
        def unique_host($host; $nets):
            all(.services | to_entries[] | select(.key != $host) |
                .key as $name | .value as $service |
                ($service.networks // {} | to_entries[] | select(.key | IN($nets[]))) |
                [$name, $service.hostname, $service.container_name, (.value.aliases // [] | .[])] |
                .[] | strings; matches_host($host) | not);
        def routes($host; $other):
            . as $model |
            .services.api as $api |
            .services[$host] as $server |
            select(all($api, $server; standard_resolver($host))) |
            ($api.networks | keys) as $api_nets |
            ($server.networks | keys) as $server_nets |
            ($api_nets + $server_nets | unique) as $nets |
            select(all($nets[]; . as $key | $model.networks[$key] | managed($model.name; $key))) |
            select($model | unique_host($host; $nets)) |
            select($other == null or ($other | unique_host($host; $nets))) |
            [$api_nets[] | select(IN($server_nets[])) | $model.networks[.].name];
        .[0] as $model | .[1] as $other |
        select($other == null or $model.name == $other.name) |
        ($model | routes($service; $other)) as $nets |
        (if $other == null then $nets
         else ($other | routes($peer; $model)) as $peer_nets | [$nets[] | select(IN($peer_nets[]))]
         end) | .[0] // empty
    '
}

database_settings() {
    # Поддерживаем DSN поставки и отклоняем неизвестный вариант, прежде чем
    # читать историю из базы, которой API может вообще не пользоваться.
    compose_route "$1" postgres >/dev/null || return 4
    jq -ce '
        .services.api as $api |
        .services.postgres as $postgres |
        select(($api.command // []) == [] and $api.entrypoint == null and
               $postgres.command == null and $postgres.entrypoint == null) |
        select(($api.environment.PGOPTIONS // "") == "") |
        select([$api.environment | keys[] | ascii_downcase | gsub("__"; ":") |
                select(test("^(aspnetcore_|dotnet_)?connectionstrings:postgres$|^[a-z0-9_]*connstr_postgres$"))] ==
               ["connectionstrings:postgres"]) |
        $postgres.environment as $db |
        [$db.POSTGRES_DB, $db.POSTGRES_USER, $db.POSTGRES_PASSWORD] as $values |
        select(all($values[]; type == "string" and length > 0 and
            (test("[;\\r\\n]") | not) and (. == gsub("^\\s+|\\s+$"; "")) and
            (startswith("\"") or startswith("\u0027") | not))) |
        select($api.environment.ConnectionStrings__Postgres ==
            ("Host=postgres;Port=5432;Database=" + $values[0] +
             ";Username=" + $values[1] + ";Password=" + $values[2])) |
        {database: $values[0], user: $values[1], password: $values[2],
         pgdata: $db.PGDATA, volumes: [$postgres.volumes[]? as $mount |
            $mount + { volume_name: (.volumes[$mount.source].name // null) }], project: .name}
    ' <<< "$1"
}

database_identity() { jq -cS 'del(.password)' <<< "$1"; }

database_client() {
    local settings="$1" client="$2" database user password; shift 2
    local -a options
    [ -n "$settings" ] || return 1
    case "$client" in
        psql) options=(-X -qAt -w -v ON_ERROR_STOP=1) ;;
        pg_dump) options=(-w -Fc) ;;
        *) return 1 ;;
    esac
    database="$(jq -er .database <<< "$settings")" &&
        user="$(jq -er .user <<< "$settings")" &&
        password="$(jq -er .password <<< "$settings")" || return 1
    # PGDATABASE передаёт буквальное имя вместо conninfo. Убираем перенаправление
    # libpq и его PGOPTIONS, чтобы TCP-адрес и search_path совпадали с API.
    { printf '%s\n' "$database" "$password"; cat; } | compose "$@" exec -T -e PGCONNECT_TIMEOUT=10 postgres \
        sh -ec 'IFS= read -r PGDATABASE
                IFS= read -r PGPASSWORD
                export PGDATABASE PGPASSWORD
                unset PGHOSTADDR PGOPTIONS PGSERVICE PGSERVICEFILE
                client="$1"; shift
                exec "$client" -h postgres -p 5432 "$@"' sh "$client" -U "$user" "${options[@]}"
}

model_pg_major() {
    jq -er '.services.postgres.image | capture("(^|/)postgres:(?<major>[0-9]+)([.-]|$)").major' <<< "$1"
}

migrations_snapshot() {
    local history mode="$1" settings="$2"; shift 2
    if [ -z "$settings" ]; then
        warn "Не удалось подтвердить, что API использует PostgreSQL этой поставки."
        return 1
    fi
    if ! history="$(migration_history_sql "$mode" | database_client "$settings" psql "$@")"; then
        warn "PostgreSQL не завершила чтение журналов EF."
        return 1
    fi
    if ! valid_migration_history <<< "$history"; then
        if grep -Fq 'public|migration|' <<< "$history"; then
            warn "Ответ PostgreSQL о журналах EF повреждён или неполон."
        else
            warn "Журнал EF ядра (public) отсутствует, пуст или не прочитан полностью."
        fi
        return 1
    fi
    printf '%s\n' "$history"
}

save_migrations_snapshot() {
    local settings="$1" history file="migrations.prev-$STAMP"
    if history="$(migrations_snapshot read "$settings")" &&
        printf 'format|%s\nattempt|%s\nfrom|%s\nto|%s\n%s\n' \
            "$MIGRATION_SNAPSHOT_FORMAT" "$STAMP" "$CURRENT" "$TARGET" "$history" |
            atomic_write "$file"; then
        say "Снимок журналов миграций: $file"
    else
        warn "Полный снимок журналов миграций снять не удалось. Штатный --rollback для этой попытки недоступен."
    fi
}

# ── Состояние переключения ──────────────────────────────────────────────────────
lock_installation() {
    command -v jq >/dev/null || stop "Для обновления и отката нужен jq."
    command -v flock >/dev/null || stop "Для обновления и отката нужен flock (пакет util-linux)."
    exec 9>> .update.lock || stop "Не удалось открыть блокировку каталога установки."
    flock -n 9 || stop "В этом каталоге уже выполняется обновление или откат."
}

file_hash() {
    local result
    result="$(sha256sum < "$1")" || return 1
    printf '%s\n' "${result%% *}"
}

atomic_write() {
    local file="$1" temporary
    temporary="$(mktemp "./$file.XXXXXX")" || return 1
    if ! cat > "$temporary" || ! mv -fT -- "$temporary" "$file"; then
        rm -f -- "$temporary"
        return 1
    fi
}

replace_config() {
    atomic_write "$2" < "$1" || stop "Не удалось заменить $2. Проверьте файлы и повторите команду."
}

version_id() { [[ "$1" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]]; }
attempt_id() { [[ "$1" =~ ^[0-9]{8}-[0-9]{6}-[0-9]+$ ]]; }

rollback_refused() {
    stop "$1 Для возврата по дампу используйте чистую базу (§9 DEPLOYMENT.md)."
}

project_of() {
    compose "$@" config | sed -nE 's/^name: ([a-z0-9][a-z0-9_-]*)$/\1/p'
}

# config --images включает также образы зависимостей. Из канонического Compose
# читаем образ именно запрошенного сервиса, не выводя настройки среды на экран.
service_images() {
    compose "$@" config | awk '
        /^services:$/ { services = 1; next }
        /^[^[:space:]]/ { services = 0 }
        services && /^  [^ ]/ { name = $1; sub(/:$/, "", name) }
        services && /^    image: / && (name == "api" || name == "web") { print name, $2 }
    '
}

# Проверяем содержимое каждой из четырёх зафиксированных конфигураций и самого снимка.
# Запись об откате затем ссылается на контрольную сумму этой записи перехода.
read_transition() {
    local id="$1" path hash i
    local -a entry
    attempt_id "$id" || return 1
    path=".update-transition-$id"
    mapfile -t entry < "$path" || return 1
    [ "${#entry[@]}" -eq 13 ] && [ "${entry[0]}" = transition-v2 ] &&
        [ "${entry[1]}" = "$id" ] && version_id "${entry[2]}" && version_id "${entry[3]}" &&
        [[ "${entry[8]}" =~ ^[a-z0-9][a-z0-9_-]*$ ]] &&
        { [ "${entry[9]}" = none ] || [[ "${entry[9]}" =~ ^[a-f0-9]{64}$ ]]; } &&
        [ "${entry[12]}" = "$(head -n 12 "$path" | sha256sum | cut -d' ' -f1)" ] || return 1

    FROM_VERSION="${entry[2]}"
    TO_VERSION="${entry[3]}"
    FROM_COMPOSE="docker-compose.yml.prev-$id"
    FROM_ENV=".env.prev-$id"
    TO_COMPOSE=".update-compose-$id"
    TO_ENV=".update-env-$id"
    TRANSITION_PROJECT="${entry[8]}"
    SNAP_HASH="${entry[9]}"
    SNAPSHOT="migrations.prev-$id"
    FROM_MODEL_HASH="${entry[10]}"
    TO_MODEL_HASH="${entry[11]}"
    TRANSITION_HASH="$(file_hash "$path")" || return 1
    i=4
    for path in "$FROM_COMPOSE" "$FROM_ENV" "$TO_COMPOSE" "$TO_ENV"; do
        hash="$(file_hash "$path")" && [ "$hash" = "${entry[i]}" ] || return 1
        i=$((i + 1))
    done
    [ "$(env_get APP_VERSION "$FROM_ENV")" = "$FROM_VERSION" ] &&
        [ "$(env_get APP_VERSION "$TO_ENV")" = "$TO_VERSION" ]
}

write_transition() {
    local env_new="$1" source_project target_project content hash path snapshot_hash=none
    local source_model explicit_source target_model source_hash target_hash explicit_hash
    source_model="$(compose_model)" &&
        explicit_source="$(compose_model -f docker-compose.yml "${OVERRIDE_ARGS[@]}" --env-file .env)" &&
        source_hash="$(model_hash "$source_model")" && explicit_hash="$(model_hash "$explicit_source")" &&
        [ "$source_hash" = "$explicit_hash" ] ||
        stop "Не удалось зафиксировать эффективную конфигурацию Compose. Проверьте COMPOSE_FILE и override."
    target_model="$(compose_model --project-directory "$PWD" -f "$NEW_DIR/docker-compose.yml" "${OVERRIDE_ARGS[@]}" --env-file "$env_new")" &&
        target_hash="$(model_hash "$target_model")" || stop "Не удалось зафиксировать целевой Compose."
    source_project="$(jq -er .name <<< "$source_model")" &&
        target_project="$(jq -er .name <<< "$target_model")" || stop "Не определено имя проекта Compose."
    [ "$source_project" = "$target_project" ] || stop "Целевой Compose меняет имя проекта с $source_project на $target_project."
    # Снимок публикуется до переключения. Признак none исключает подстановку другого снимка.
    if [ -f "migrations.prev-$STAMP" ]; then
        snapshot_hash="$(file_hash "migrations.prev-$STAMP")" || stop "Не удалось прочитать сохранённый снимок."
    fi
    replace_config "$NEW_DIR/docker-compose.yml" ".update-compose-$STAMP"
    replace_config "$env_new" ".update-env-$STAMP"
    content="$(printf '%s\n' transition-v2 "$STAMP" "$CURRENT" "$TARGET")"
    for path in "docker-compose.yml.prev-$STAMP" ".env.prev-$STAMP" ".update-compose-$STAMP" ".update-env-$STAMP"; do
        hash="$(file_hash "$path")" || stop "Не удалось проверить сохранённый файл $path."
        content+=$'\n'"$hash"
    done
    content+=$'\n'"$source_project"$'\n'"$snapshot_hash"$'\n'"$source_hash"$'\n'"$target_hash"
    write_checksums .update-transition-"$STAMP" "$content" || stop "Не удалось записать переход $STAMP."
    printf '%s\n' "$STAMP" | atomic_write "$PENDING_TRANSITION" ||
        stop "Не удалось записать начало переключения $STAMP."
}

write_checksums() {
    local path="$1" content="$2" hash
    hash="$(printf '%s\n' "$content" | sha256sum | cut -d' ' -f1)" || return 1
    printf '%s\n%s\n' "$content" "$hash" | atomic_write "$path"
}

config_matches() {
    cmp -s docker-compose.yml "$1" && cmp -s .env "$2"
}

clear_pending_transition() {
    rm -f -- "$PENDING_TRANSITION" || stop "Не удалось закрыть запись переключения $PENDING_TRANSITION."
}

activate_transition() {
    printf '%s\n' "$1" | atomic_write "$ACTIVE_TRANSITION" || stop "Не удалось отметить активный переход $1."
    clear_pending_transition
}

resolve_pending_transition() {
    [ -e "$PENDING_TRANSITION" ] || return 0
    local id
    id="$(cat "$PENDING_TRANSITION")" && read_transition "$id" ||
        rollback_refused "Запись незавершённого переключения повреждена. Восстановите установку и выполните --abort-rollback ВЕРСИЯ."
    if config_matches "$TO_COMPOSE" "$TO_ENV"; then
        activate_transition "$id"
    elif config_matches "$FROM_COMPOSE" "$FROM_ENV"; then
        clear_pending_transition
    else
        rollback_refused "Рабочие файлы частично переключены. Восстановите согласованную установку и выполните --abort-rollback ВЕРСИЯ."
    fi
}

read_expected_history() {
    local id="$1" header="" attempt="" from="" to=""
    if [ "$SNAP_HASH" = none ] || [ ! -f "$SNAPSHOT" ]; then
        rollback_refused "Нет полного снимка журналов для активной попытки $id."
    fi
    {
        read -r header && read -r attempt && read -r from && read -r to || true
        EXPECTED_HISTORY="$(cat)"
    } < "$SNAPSHOT"
    [ "$header" = "format|$MIGRATION_SNAPSHOT_FORMAT" ] ||
        rollback_refused "Старый или неизвестный формат снимка $SNAPSHOT: нельзя подтвердить журналы всех модулей."
    [ "$attempt" = "attempt|$id" ] && [ "$from" = "from|$FROM_VERSION" ] && [ "$to" = "to|$TO_VERSION" ] ||
        rollback_refused "Снимок $SNAPSHOT относится к другой попытке или выпускам."
    valid_migration_history <<< "$EXPECTED_HISTORY" && [ "$(file_hash "$SNAPSHOT")" = "$SNAP_HASH" ] ||
        rollback_refused "Снимок $SNAPSHOT повреждён или неполон."
}

write_rollback_state() {
    local phase="$1" garage_hash="${2:-$ROLLBACK_GARAGE_HASH}" content
    content="$(printf '%s\n' rollback-v2 "$ROLLBACK_ID" "$TRANSITION_HASH" "$phase" "$garage_hash")"
    write_checksums "$ROLLBACK_STATE" "$content" || stop "Не удалось сохранить состояние отката. API оставлен остановленным."
    ROLLBACK_PHASE="$phase"
    ROLLBACK_GARAGE_HASH="$garage_hash"
}

load_rollback_state() {
    local -a entry
    mapfile -t entry < "$ROLLBACK_STATE" || return 1
    [ "${#entry[@]}" -eq 6 ] && [ "${entry[0]}" = rollback-v2 ] &&
        [ "${entry[5]}" = "$(head -n 5 "$ROLLBACK_STATE" | sha256sum | cut -d' ' -f1)" ] &&
        read_transition "${entry[1]}" && [ "$TRANSITION_HASH" = "${entry[2]}" ] || return 1
    ROLLBACK_ID="${entry[1]}"
    [ -f "$ACTIVE_TRANSITION" ] && [ "$(cat "$ACTIVE_TRANSITION")" = "$ROLLBACK_ID" ] || return 1
    case "${entry[3]}" in
        prepared|mirrored|starting|starting-mirrored) ROLLBACK_PHASE="${entry[3]}" ;;
        *) return 1 ;;
    esac
    ROLLBACK_GARAGE_HASH="${entry[4]}"
    case "$ROLLBACK_PHASE" in
        mirrored|starting-mirrored) [[ "$ROLLBACK_GARAGE_HASH" =~ ^[a-f0-9]{64}$ ]] || return 1 ;;
        *) [ "$ROLLBACK_GARAGE_HASH" = none ] || return 1 ;;
    esac
    { cmp -s .env "$FROM_ENV" || cmp -s .env "$TO_ENV"; } &&
        { cmp -s docker-compose.yml "$FROM_COMPOSE" || cmp -s docker-compose.yml "$TO_COMPOSE"; }
}

project_api_ids() {
    local project="$1"; shift
    docker ps "$@" -q --no-trunc --filter "label=com.docker.compose.project=$project" \
        --filter 'label=com.docker.compose.service=api'
}

stop_project_api() {
    local project="$1" remaining
    say "Останавливаем API перед финальной сверкой журналов."
    compose -p "$project" -f "$TO_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$TO_ENV" stop -t 30 api ||
        rollback_refused "Не удалось остановить API проекта $project."
    remaining="$(project_api_ids "$project" -a --filter status=running --filter status=restarting --filter status=paused --filter status=removing)" &&
        [ -z "$remaining" ] || rollback_refused "Не удалось подтвердить остановку всех контейнеров API проекта $project."
}

clear_release_reference() {
    rm -f -- "$RELEASE_REF" || stop "Не удалось удалить эталон $RELEASE_REF. Исправьте ошибку и повторите команду."
}

# Снимаем отметку активного перехода до закрытия записи отката, чтобы её нельзя было использовать снова.
invalidate_transition() {
    rm -f -- "$ACTIVE_TRANSITION" "$PENDING_TRANSITION" ||
        stop "Не удалось погасить ссылку на переход. Исправьте ошибку и повторите команду."
}


do_rollback() {
    preflight_common
    local now pg_prev pg_target from_model to_model from_db to_db current_model
    compose_overrides
    ROLLBACK_PHASE=""
    ROLLBACK_GARAGE_HASH=none
    if [ -e "$ROLLBACK_STATE" ]; then
        load_rollback_state ||
            rollback_refused "Запись начатого отката или рабочая конфигурация повреждена. Восстановите установку и выполните --abort-rollback ВЕРСИЯ."
    else
        resolve_pending_transition
        if [ ! -f "$ACTIVE_TRANSITION" ]; then
            rollback_refused "Нет записи активного перехода. Снимки старого формата содержат только журнал ядра."
        fi
        ROLLBACK_ID="$(cat "$ACTIVE_TRANSITION")"
        read_transition "$ROLLBACK_ID" && config_matches "$TO_COMPOSE" "$TO_ENV" ||
            rollback_refused "Активная конфигурация не соответствует записанному переходу."
    fi
    head2 "Откат $TO_VERSION → $FROM_VERSION"
    read_expected_history "$ROLLBACK_ID"
    pg_prev="$(pg_major_of "$FROM_COMPOSE")"
    pg_target="$(pg_major_of "$TO_COMPOSE")"
    [ -n "$pg_prev" ] && [ "$pg_prev" = "$pg_target" ] ||
        rollback_refused "Мажорная версия PostgreSQL меняется или неизвестна: $pg_target → $pg_prev (§8.6 DEPLOYMENT.md)."
    from_model="$(compose_model -f "$FROM_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$FROM_ENV")" &&
        to_model="$(compose_model -f "$TO_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$TO_ENV")" &&
        [ "$(model_hash "$from_model")" = "$FROM_MODEL_HASH" ] &&
        [ "$(model_hash "$to_model")" = "$TO_MODEL_HASH" ] ||
        rollback_refused "Эффективный Compose отличается от записанного перехода. Проверьте окружение и override."
    pg_prev="$(model_pg_major "$from_model")" && pg_target="$(model_pg_major "$to_model")" &&
        [ "$pg_prev" = "$pg_target" ] ||
        rollback_refused "Эффективный мажор PostgreSQL меняется или неизвестен (§8.6 DEPLOYMENT.md)."
    from_db="$(database_settings "$from_model")" && to_db="$(database_settings "$to_model")" &&
        [ "$(database_identity "$from_db")" = "$(database_identity "$to_db")" ] ||
        rollback_refused "Нельзя подтвердить, что оба выпуска используют одну PostgreSQL."
    # Проверяем набор файлов запуска до остановки, пока рабочая пара ещё целиком целевая.
    if [ -z "$ROLLBACK_PHASE" ]; then
        current_model="$(compose_model)" && [ "$(model_hash "$current_model")" = "$TO_MODEL_HASH" ] ||
            rollback_refused "Рабочий Compose не указывает на записанный переход. Проверьте COMPOSE_FILE и override."
    fi
    stop_project_api "$TRANSITION_PROJECT"
    now="$(migrations_snapshot drain "$to_db" -p "$TRANSITION_PROJECT" -f "$TO_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$TO_ENV")" ||
        rollback_refused "Не удалось дождаться завершения миграций или прочитать все журналы EF. API оставлен остановленным."
    if [ "$now" != "$EXPECTED_HISTORY" ]; then
        rollback_refused "$(printf 'Журналы EF изменились. API оставлен остановленным:\n%s' \
            "$(diff -u --label 'до обновления' --label 'сейчас' \
                <(printf '%s\n' "$EXPECTED_HISTORY") <(printf '%s\n' "$now") || true)")"
    fi
    say "Все журналы миграций совпадают."
    if [ -z "$ROLLBACK_PHASE" ]; then
        write_rollback_state prepared
    fi
    if [ "$(storage_kind_of "$TO_COMPOSE")" = garage ] && [ "$(storage_kind_of "$FROM_COMPOSE")" = minio ]; then
        rollback_storage "$from_model" "$to_model"
    fi
    replace_config "$FROM_COMPOSE" docker-compose.yml
    replace_config "$FROM_ENV" .env
    clear_release_reference
    current_model="$(compose_model)" && [ "$(model_hash "$current_model")" = "$FROM_MODEL_HASH" ] ||
        stop "Рабочий Compose не восстанавливает прежнюю эффективную конфигурацию. Проверьте COMPOSE_FILE и override."
    case "$ROLLBACK_PHASE" in
        mirrored|starting-mirrored) write_rollback_state starting-mirrored ;;
        *) write_rollback_state starting ;;
    esac
    compose up -d || stop "Не удалось запустить прежний выпуск. Проверьте docker compose logs и повторите --rollback."
    drop_left_converter
    WEB_PORT="$(env_get WEB_PORT)"; WEB_PORT="${WEB_PORT:-8080}"
    wait_for_version "$FROM_VERSION" || stop \
        "Прежняя версия не ответила за отведённое время. Проверьте docker compose logs --tail=50 api и повторите --rollback."
    rm -f -- "$ROLLBACK_STATE" || stop "Не удалось закрыть откат. Проверьте доступ и повторите --rollback."
    invalidate_transition
    say "Откат завершён: система работает на $FROM_VERSION."
}


storage_settings() {
    jq -ce --arg endpoint "$1" '
        .services.api |
        if (.command // []) == [] and .entrypoint == null then .
        else error("Параметры S3 API нельзя подтвердить при переопределении command или entrypoint.")
        end | .environment as $env |
        # ASP.NET Core объединяет ключи после замены __ на : и без учёта регистра.
        if any($env | keys[];
            (ascii_downcase | gsub("__"; ":") |
                test("^(aspnetcore_|dotnet_)?blobstorage:(endpoint|usessl|accesskey|secretkey|bucket)$")) and
            (IN("BlobStorage__Endpoint", "BlobStorage__UseSSL", "BlobStorage__AccessKey",
                "BlobStorage__SecretKey", "BlobStorage__Bucket") | not))
        then error("Параметры S3 API должны быть заданы только штатными ключами BlobStorage__*.")
        else . end |
        select($env.BlobStorage__Endpoint == $endpoint and
               (($env.BlobStorage__UseSSL // "false") | ascii_downcase) == "false") |
        [$env.BlobStorage__AccessKey, $env.BlobStorage__SecretKey, $env.BlobStorage__Bucket] |
        select(all(.[]; type == "string" and length > 0 and (test("[\\r\\n]") | not))) |
        select(.[2] | test("^[a-z0-9][a-z0-9.-]*$"))
    ' <<< "$2"
}

mc_image_of() {
    grep -oE 'image:[[:space:]]*[^[:space:]]*mc:[^[:space:]]+' "$1" | sed -nE '1s/^image:[[:space:]]*//p'
}

garage_inventory() {
    local net="$1" mc_image="$2" settings="$3"
    local -a s3
    mapfile -t s3 < <(jq -r '.[]' <<< "$settings")
    docker run --rm --pull never --network "$net" --entrypoint /bin/sh \
        -e S3_KEY="${s3[0]}" -e S3_SECRET="${s3[1]}" -e S3_BUCKET="${s3[2]}" "$mc_image" -ec '
        mc alias set garage http://garage:3900 "$S3_KEY" "$S3_SECRET" >/dev/null
        mc ls --recursive --json "garage/$S3_BUCKET"
    ' | jq -cSe -s '
        if all(.[]; .status == "success" and .type == "file" and
            (.key | type == "string") and (.etag | type == "string" and length > 0) and
            (.lastModified | type == "string" and length > 0) and (.size | type == "number"))
        then map({key, etag, lastModified, size}) | sort_by(.key)
        else error("Проверка состава Garage не завершилась") end
    ' | sha256sum | cut -d' ' -f1
}

rollback_storage() {
    local from_model="$1" to_model="$2"
    local ids image previous_image target_image cid mc_image net minio garage inventory checked=""
    local valid=1 old_container=0
    previous_image="$(jq -er .services.api.image <<< "$from_model")" &&
        target_image="$(jq -er .services.api.image <<< "$to_model")" &&
        [ "$previous_image" != "$target_image" ] ||
        stop "Не удалось различить образы двух выпусков. API остановлен. Сверьте Garage и MinIO вручную (§8.7)."
    ids="$(project_api_ids "$TRANSITION_PROJECT" -a)" || stop "Не удалось установить состояние контейнеров API. Повторите --rollback."
    for cid in $ids; do
        image="$(docker inspect -f '{{.Config.Image}}' "$cid")" || image=""
        if [ "$image" = "$previous_image" ]; then old_container=1; else valid=0; fi
    done
    mc_image="$(mc_image_of "$FROM_COMPOSE")" && [ -n "$mc_image" ] ||
        stop "В $FROM_COMPOSE нет образа mc. Сверьте хранилища вручную (§8.7)."
    garage="$(storage_settings garage:3900 "$to_model")" && minio="$(storage_settings minio:9000 "$from_model")" &&
        net="$(compose_route "$to_model" garage "$from_model" minio)" ||
        stop "Не удалось подтвердить параметры и общую сеть Garage и MinIO из конфигураций API. Сверьте хранилища вручную (§8.7)."
    storage_on_network garage "$net" -f "$TO_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$TO_ENV" ||
        stop "Garage недоступен в сети $net. Запустите только garage без API и повторите --rollback."
    if [ "$ROLLBACK_GARAGE_HASH" != none ] && [ "$valid" -eq 1 ] &&
        checked="$(garage_inventory "$net" "$mc_image" "$garage")" && [ "$checked" = "$ROLLBACK_GARAGE_HASH" ]; then
        say "Перенос Garage → MinIO уже сверён, состав Garage совпадает."
        return
    fi
    case "$ROLLBACK_PHASE" in
        starting*)
            stop "Garage мог измениться, а прежний API уже мог писать в MinIO. API оставлен остановленным. Сверьте оба хранилища вручную (§8.7) и выполните --abort-rollback ВЕРСИЯ." ;;
    esac
    [ "$old_container" -eq 0 ] || stop "Найден контейнер прежнего API: MinIO мог измениться. Сверьте хранилища вручную (§8.7)."
    write_rollback_state prepared none
    compose -p "$TRANSITION_PROJECT" -f "$TO_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$TO_ENV" rm -f api ||
        stop "Не удалось удалить остановленные контейнеры API. Повторите --rollback."
    ids="$(project_api_ids "$TRANSITION_PROJECT" -a)" && [ -z "$ids" ] ||
        stop "После удаления остались контейнеры API. Проверьте проект и повторите --rollback."
    head2 "Возвращаем файлы в MinIO при остановленном API"
    compose -f "$FROM_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$FROM_ENV" up -d --no-deps minio ||
        stop "Не удалось поднять MinIO. API оставлен остановленным. Повторите --rollback."
    storage_on_network minio "$net" -f "$FROM_COMPOSE" "${OVERRIDE_ARGS[@]}" --env-file "$FROM_ENV" ||
        stop "MinIO недоступен в сети $net. API оставлен остановленным. Повторите --rollback."
    local -a source destination
    mapfile -t source < <(jq -r '.[]' <<< "$garage")
    mapfile -t destination < <(jq -r '.[]' <<< "$minio")

    # mirror_blobs загружает mc при необходимости; до сверки отдельно фиксируем
    # поколения объектов Garage, чтобы при продолжении обнаружить даже удалённый API.
    docker image inspect "$mc_image" >/dev/null 2>&1 || docker pull "$mc_image" ||
        stop "Не удалось получить образ mc для сверки Garage."
    inventory="$(garage_inventory "$net" "$mc_image" "$garage")" ||
        stop "Не удалось прочитать состав Garage. Проверьте хранилище и повторите --rollback."
    mirror_blobs "$net" "$mc_image" "${destination[@]}" "${source[@]}" back &&
        checked="$(garage_inventory "$net" "$mc_image" "$garage")" && [ "$inventory" = "$checked" ] ||
        stop "Перенос Garage → MinIO не сверился. API оставлен остановленным. Устраните причину и повторите --rollback (§8.7)."
    write_rollback_state mirrored "$checked"
}

probe_minio() {
    local model="$1" net image settings
    local -a s3
    net="$(compose_route "$model" minio)" && storage_on_network minio "$net" &&
        image="$(mc_image_of docker-compose.yml)" && [ -n "$image" ] &&
        settings="$(storage_settings minio:9000 "$model")" || return 1
    mapfile -t s3 < <(jq -r '.[]' <<< "$settings")
    docker run --rm --pull never --network "$net" --entrypoint /bin/sh \
        -e MINIO_KEY="${s3[0]}" -e MINIO_SECRET="${s3[1]}" -e MINIO_BUCKET="${s3[2]}" "$image" -ec '
        mc alias set minio http://minio:9000 "$MINIO_KEY" "$MINIO_SECRET" >/dev/null
        mc ls "minio/$MINIO_BUCKET" >/dev/null
    '
}

probe_garage() {
    local model="$1" net image settings
    local -a s3
    net="$(compose_route "$model" garage)" && storage_on_network garage "$net" &&
        image="$(jq -er .services.web.image <<< "$model")" &&
        settings="$(storage_settings garage:3900 "$model")" || return 1
    mapfile -t s3 < <(jq -r '.[]' <<< "$settings")
    docker run --rm --pull never --network "$net" --entrypoint /bin/sh \
        -e S3_KEY="${s3[0]}" -e S3_SECRET="${s3[1]}" -e S3_BUCKET="${s3[2]}" "$image" -ec '
        curl_local() { curl --noproxy "*" "$@"; }
        curl_local --fail --silent --show-error --max-time 15 \
            --aws-sigv4 "aws:amz:us-east-1:s3" --user "$S3_KEY:$S3_SECRET" \
            "http://garage:3900/$S3_BUCKET?list-type=2&max-keys=1" >/dev/null
    '
}

abort_rollback() {
    preflight_common
    local project running images storage archive model db
    if [ ! -e "$ROLLBACK_STATE" ] && [ ! -e "$PENDING_TRANSITION" ]; then
        stop "Нет незавершённого отката или переключения."
    fi
    [ "$CURRENT" = "$TARGET" ] ||
        stop "Восстановленный APP_VERSION=$CURRENT отличается от указанного выпуска $TARGET."
    project="$(project_of)" && [ -n "$project" ] || stop "Рабочие файлы Compose и .env не образуют действующей конфигурации."
    running="$(project_api_ids "$project" -a --filter status=running --filter status=restarting --filter status=paused --filter status=removing)" &&
        [ -z "$running" ] || stop "Сначала остановите API проекта $project и проверьте его контейнеры."
    images="$(service_images)" &&
        grep -Fxq "api ghcr.io/$REPO-api:$TARGET" <<< "$images" &&
        grep -Fxq "web ghcr.io/$REPO-web:$TARGET" <<< "$images" ||
        stop "Эффективный Compose не указывает на образы API и web выпуска $TARGET."
    model="$(compose_model)" && db="$(database_settings "$model")" &&
        printf 'SELECT 1;\n' | database_client "$db" psql | grep -Fx 1 >/dev/null ||
        stop "Восстановленная PostgreSQL недоступна с настройками API."
    storage="$(storage_kind_of docker-compose.yml)"
    case "$storage" in
        garage) probe_garage "$model" || stop "Garage недоступен с настройками API. Сверьте ключ, секрет и бакет по §8.7." ;;
        minio) probe_minio "$model" || stop "MinIO недоступен с настройками API. Сверьте ключ, секрет и бакет по §8.7." ;;
        *) stop "Не удалось определить хранилище восстановленного выпуска." ;;
    esac
    clear_release_reference
    if [ -e "$ROLLBACK_STATE" ]; then
        invalidate_transition
        archive="$(mktemp .update-rollback.aborted.XXXXXX)" &&
            mv -fT -- "$ROLLBACK_STATE" "$archive" || stop "Не удалось закрыть запись отката. Повторите --abort-rollback $TARGET."
        say "Запись прекращённого отката сохранена: $archive."
    else
        archive="$(mktemp .update-switch.aborted.XXXXXX)" &&
            rm -f -- "$ACTIVE_TRANSITION" &&
            mv -fT -- "$PENDING_TRANSITION" "$archive" || stop "Не удалось закрыть запись переключения. Повторите --abort-rollback $TARGET."
        say "Запись прекращённого переключения сохранена: $archive."
    fi
    say "Операция прекращена. API остановлен, доступно штатное обновление вперёд."
}

# ── Ожидание результата ─────────────────────────────────────────────────────────
# Ждём не «контейнер запустился», а «система отвечает ТОЙ версией»: запущенный контейнер ничего не
# обещает — api поднимается до пяти с лишним минут (20 с + 30×10 с healthcheck), и всё это время
# web отдаёт 502. Поэтому единственный честный признак успеха — номер версии в ответе.
wait_for_version() {
    local want="$1" deadline=$((SECONDS + 420)) got=""
    say "Ждём ответа системы на http://localhost:$WEB_PORT/api/version (до 7 минут)…"
    while [ $SECONDS -lt $deadline ]; do
        got="$(curl_local -fsS --max-time 5 "http://localhost:$WEB_PORT/api/version" 2>/dev/null \
               | grep -oE '"version"[[:space:]]*:[[:space:]]*"[^"]+"' | grep -oE '[0-9][^"]*' || true)"
        [ "$got" = "$want" ] && { say "Ответила версия $got."; return 0; }
        sleep 5
    done
    [ -n "$got" ] && warn "Система отвечает версией $got, а ожидалась $want."
    return 1
}

# ── Разовые оговорки — только тем, кого касаются ────────────────────────────────
# Инструкция рассказывает про них всем и навсегда; скрипт знает, ОТКУДА и КУДА вы идёте, и молчит
# про то, что вас не касается: рубеж, оставшийся позади, и рубеж, до которого ещё идти, одинаково
# не ваше дело (crosses).
legacy_notes() {
    # Модуль «Счета и накладные» приходит выключенным, и молчит об этом всё: система поднимается
    # зелёной, раздела счетов просто нет. Шаги — руками, и знает о них только тот, кто прочёл.
    if crosses "2.0.0"; then
        warn "$(cat <<'EOF'
С 2.0.0 в системе есть модуль «Счета и накладные». Включается он не сам — шаги после обновления
(подробно — DEPLOYMENT.md §8.4):
  • впишите в .env MODULES_ENABLED=id,costs и выполните docker compose up -d. Без этого раздела
    счетов нет, а наборы данных со счетами не перераспознаются;
  • проверьте роли «Бухгалтер» и «Снабженец»: роль, у которой состав прав меняли руками, новых
    прав модуля сама не получает — выдайте их в «Настройка системы → Роли и права»;
  • выберите часовой пояс компании («Настройки» → «Компания»): пока он не выбран, сутки в учёте
    считаются по UTC.
EOF
)"
    fi

    if brings_converter; then
        warn "$(cat <<'EOF'
С этой версией в поставке появляется ещё один контейнер — конвертер офисных файлов (converter):
счёт в Excel или Word превращается в PDF, по которому работают просмотр и распознавание.

Что это значит для сервера:
  • образ gotenberg/gotenberg — около 450 МБ загрузки и 1,5 ГБ на диске Docker;
  • до 1 ГБ памяти в работе (потолок — CONVERTER_MEMORY_LIMIT в .env);
  • наружу контейнер не ходит и порт на хост не публикует — открывать ничего не нужно.

Если образ не загрузится (закрытый контур, зеркало реестра без него), обновление остановится на
загрузке образов. Завезите его так же, как остальные сторонние образы: postgres и garage.
EOF
)"
    fi

    if crosses "0.139.0" && compose ps --services --status running 2>/dev/null | grep -qx ollama; then
        warn "$(cat <<'EOF'
У вас работает контейнер ollama, а с 0.139.0 он поднимается только по профилю Compose.

Обновление его не выключит: `up -d` контейнер отключённого профиля не трогает. Но исчезнет он
навсегда в день, когда контейнер уберут — явным `rm`, чисткой `docker system prune`, переносом на
другой сервер. Решите сейчас (§7 DEPLOYMENT.md):
  • пользуетесь  — впишите в .env COMPOSE_PROFILES=ollama и OLLAMA_MODEL=…
  • не пользуетесь — docker compose rm -sf ollama ollama-init, и выключите движок в
    «Настройка системы → Настройки → Поиск и распознавание» (сохранённая модель живёт в базе,
    очистку .env она переживёт).
EOF
)"
    fi

    if crosses "0.137.0"; then
        warn "$(cat <<'EOF'
Вы переходите с поставки сборкой из исходников на готовые образы (0.137.0). Тома, имена сервисов и
данные те же. Локально собранные образы после обновления можно удалить: docker image prune.
EOF
)"
    fi

    if crosses "0.91.0"; then
        warn "$(cat <<'EOF'
Разово при переходе с версии ниже 0.91.0: том dp_keys создавался от root, и владелец у него сам не
поменяется. Сервер сможет читать ключи, но не сможет выписать очередной — и через несколько недель
ссылки сброса пароля начнут отказывать. Выполните ОДИН раз (ключ --entrypoint обязателен, без него
аргументы достанутся серверу приложений и он молча запустится вместо chown):

  docker compose run --rm --user root --entrypoint chown api -R app:app /app/dp-keys
EOF
)"
    fi
}

# ── Остановка 3: мажорная версия PostgreSQL ─────────────────────────────────────
# Единственный рубеж, который скрипт не переводит сам, а ОТКАЗЫВАЕТСЯ переходить (issue #880).
#
# С 0.158.0 поставка едет на PostgreSQL 18. Мажор — не смена тега: кластер 16 новый сервер не
# читает, а официальный образ 18-й версии вдобавок сменил раскладку (данные в подкаталоге с
# номером мажора, том — `/var/lib/postgresql`, а не `/var/lib/postgresql/data`).
#
# Отказ громкий — но только потому, что ИМЯ ТОМА в поставке оставлено прежним. Проверено на живых
# контейнерах: прежний том (кластер 16), смонтированный по новому пути, образ 18 не принимает и
# выходит с кодом 1; а вот НОВЫЙ том по новому пути он поднимает ПУСТЫМ, и система встаёт чистой.
# Первая редакция этой правки том переименовывала — то есть ровно это и получала бы. Здесь и в
# compose стоит одна и та же конструкция, и разъезжаться им нельзя.
#
# Значит цена слепого обновления — не потерянные данные, а система, которая не поднялась. Плохая
# новость: узнать об этом посреди обновления, на боевом сервере, дороже всего.
#
# Почему отказ, а не автоматика. Перенос — это дамп, пересоздание тома и восстановление; каждый
# шаг обратим по отдельности, а вместе они складываются в операцию, где ошибка стоит базы. Скрипт,
# который делает это молча за администратора, отнимает у него единственный момент, когда он ещё
# может остановиться. Поэтому здесь — стоп и адрес процедуры, а не «сейчас всё сделаем».
check_postgres_major() {
    crosses "0.158.0" || return 0
    stop "$(cat <<EOF
Выпуск 0.158.0 переводит систему на PostgreSQL 18, а у вас работает 16. Одним обновлением это не
делается: данные придётся перенести, и скрипт намеренно не берётся за это сам.

Что произойдёт, если всё-таки продолжить (проверено, не предположение): контейнер базы НЕ
ЗАПУСТИТСЯ — образ 18 увидит кластер 16 и откажется, объяснив причину. Данные при этом целы, но
система будет лежать, пока вы не вернёте прежние docker-compose.yml и .env.

Процедура — §8.6 DEPLOYMENT.md «Переход на PostgreSQL 18». Коротко: снять дамп работающей базой и
УБЕДИТЬСЯ, что он не пуст; остановить систему; удалить том прежнего кластера; поднять базу 18 и
восстановить в неё дамп; и только потом поднимать остальное. Занимает минуты, но требует, чтобы вы
были у консоли: страховка здесь — дамп, а не том, и проверить его — ваш шаг, не мой.
EOF
)"
}

# ── Остановка 4: место под перенос файлов в новое хранилище ─────────────────────
# С 0.160.0 поставка едет на Garage (issue #885). В отличие от рубежа PostgreSQL выше, этот скрипт
# переходит САМ: данные не остаются на месте в другом формате, а копируются из одного хранилища в
# другое — операция обратимая, пока прежний том цел, и потому её незачем перекладывать на человека.
#
# Но у неё есть цена, и её называют ДО начала, а не обнаруживают по ходу:
#   — нужно место: какое-то время файлы лежат в ОБОИХ хранилищах;
#   — нужен простой: приложение останавливается на время копирования, иначе файл, записанный после
#     того как зеркало прошло его каталог, потеряется молча (см. migrate_blobs).
# Свободное место спрашиваем ИЗНУТРИ контейнера, на смонтированном томе, а не `df` по
# DockerRootDir. Причина не в удобстве: этого каталога на хосте может не быть вовсе — Docker
# Desktop держит его в своей виртуальной машине, удалённый демон вообще на другой машине. Проверено:
# `df /var/lib/docker` там отвечает «No such file or directory», и проверка места молча
# превращалась бы в «не смогли измерить» на всех таких хостах. Том же виден оттуда, откуда и
# пишется, — из контейнера.
# ⚠️ Ни awk, ни sed, ни grep внутри этого контейнера НЕ ЗОВЁМ: в образе mc их нет. Проверено —
# есть df, du, cut, tr, head, tail, expr, и всё. Первая редакция считала место через awk и молча
# получала пустую строку: проверка места превращалась в «не смогли измерить» ВСЕГДА, то есть
# существовала на словах.
storage_free_kb() {
    local vol="$1" image="$2"
    docker run --rm -v "$vol:/data:ro" --entrypoint /bin/sh "$image" \
        -c "df -Pk /data | tail -1 | tr -s ' ' | cut -d' ' -f4" 2>/dev/null || true
}

# Размер прежнего хранилища в килобайтах. Считаем по ТОМУ, а не спрашиваем MinIO: том виден и
# когда контейнер уже остановлен, а образ для счёта берём тот, что и так есть на хосте.
storage_used_kb() {
    local vol="$1" image="$2"
    docker run --rm -v "$vol:/data:ro" --entrypoint /bin/sh "$image" \
        -c 'du -sk /data 2>/dev/null | cut -f1' 2>/dev/null || true
}

check_storage_migration() {
    crosses_storage || return 0

    local mc_image project vol used_kb free_kb used_mb free_mb
    mc_image="$(grep -oE 'image:[[:space:]]*[^[:space:]]*mc:[^[:space:]]+' docker-compose.yml | sed -E 's/^image:[[:space:]]*//' | head -1 || true)"
    [ -n "$mc_image" ] || stop "$(cat <<EOF
В docker-compose.yml не нашёлся образ клиента mc — а именно им переносятся файлы в новое
хранилище. Похоже, файл правили: верните сервис createbuckets или перенесите файлы вручную по
§8.7 DEPLOYMENT.md, и только потом обновляйтесь.
EOF
)"

    # Том спрашиваем у САМОГО КОНТЕЙНЕРА, а не собираем из имени проекта. Имя можно переопределить
    # (`COMPOSE_PROJECT_NAME` в .env), и собранное «на глазок» `<name>_minio_data` тогда указывает в
    # никуда: `docker run -v` создал бы НОВЫЙ пустой том, `du` вернул бы ноль, и проверка места
    # прошла бы, отчитавшись «файлов 0 МБ».
    vol="$(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/data"}}{{.Name}}{{end}}{{end}}' \
        "$(compose ps -q minio 2>/dev/null | head -1)" 2>/dev/null || true)"
    if [ -z "$vol" ]; then
        warn "Контейнер прежнего хранилища не найден — объём файлов и запас места не измерить. Перенос возможен, но оцените запас сами."
        say "Во время переноса приложение будет остановлено — иначе файл, записанный по ходу копирования, потерялся бы молча."
        return 0
    fi

    used_kb="$(storage_used_kb "$vol" "$mc_image")"
    free_kb="$(storage_free_kb "$vol" "$mc_image")"

    # Не смогли измерить — не выдумываем: говорим об этом и идём дальше. Отказ здесь стоил бы
    # обновления там, где места на самом деле вдоволь, а «неизвестно» честнее нуля.
    if [ -z "$used_kb" ] || [ -z "$free_kb" ]; then
        warn "Не удалось измерить объём файлов или свободное место — перенос всё равно возможен, но оцените запас сами."
        return 0
    fi

    used_mb=$((used_kb / 1024))
    free_mb=$((free_kb / 1024))
    say "Файлов в прежнем хранилище: ${used_mb} МБ; свободно на диске Docker: ${free_mb} МБ."

    # Верхняя граница: Garage сжимает блоки zstd (на нашей библиотеке вышло ~70% исходного), но
    # рассчитывать на сжатие чужих данных нельзя — они могут быть уже сжаты.
    if [ "$free_kb" -lt "$used_kb" ]; then
        stop "$(cat <<EOF
Для переноса не хватит места: файлы занимают ${used_mb} МБ, а на диске Docker свободно ${free_mb} МБ.

Во время перехода файлы лежат в ОБОИХ хранилищах — прежнее не удаляется, оно остаётся страховкой
и точкой отката. Освободите место (./update.sh --gc уберёт старые образы системы) и повторите.
Ничего не менялось: система работает на $CURRENT.
EOF
)"
    fi

    say "Во время переноса приложение будет остановлено — иначе файл, записанный по ходу копирования, потерялся бы молча."
}

# ── Фоновые задачи ──────────────────────────────────────────────────────────────
# Спрашиваем базу, а не интерфейс: пилюля задач показывает только СВОИ задачи, а помешает как раз
# чужая — чужая сборка комплекта или распознавание оборвутся и сами не возобновятся.
#
# `group by "Status"`, а не `group by 1`: единица указывает на первое выражение SELECT, а там стоит
# конкатенация со счётчиком, и PostgreSQL отвечает «aggregate functions are not allowed in GROUP
# BY». Именно этот запрос и падал молча, пока ошибку глушило `2>/dev/null`: проверка отвечала
# «задач нет» ВСЕГДА. Нашлось в ту же минуту, как ошибки перестали проглатываться.
check_jobs() {
    local settings="$1" out rc=0
    out="$(
        database_client "$settings" psql <<'SQL' 2>&1
select "Status" || ': ' || count(*) from jobs where "Status" in ('Queued','Running') group by "Status";
SQL
    )" || rc=$?

    # Не сумели спросить — не делаем вид, что спросили. Пустой ответ на неудавшемся запросе выглядит
    # ровно как «задач нет», и обновление сносило бы чужую сборку комплекта, отчитавшись, что
    # проверило (поймано ревью).
    if [ "$rc" -ne 0 ]; then
        if [ "$FORCE" -eq 1 ]; then
            warn "Спросить базу о фоновых задачах не удалось — идём дальше, потому что указан --force."
            return 0
        fi
        stop "$(printf 'Не удалось спросить базу о незавершённых фоновых задачах:\n\n%s\n\n%s' \
            "$(printf '%s' "$out" | tail -3)" \
            "Проверьте, что контейнер postgres работает и строка подключения API действительна. Обойти проверку — --force.")"
    fi

    out="$(printf '%s' "$out" | grep -v '^[[:space:]]*$' || true)"
    [ -n "$out" ] || return 0

    if [ "$FORCE" -eq 1 ]; then
        warn "Незавершённые фоновые задачи ($out) — обновляемся, потому что указан --force. Новая версия пометит их неудавшимися."
        return 0
    fi
    stop "$(cat <<EOF
В системе есть незавершённые фоновые задачи:
$out

Перезапуск их оборвёт: сборка комплекта и распознавание сами не возобновятся, новая версия при
старте пометит их неудавшимися. Дождитесь завершения — или запустите с --force, если решили, что
эти задачи не жалко.
EOF
)"
}

# ── Дамп базы ───────────────────────────────────────────────────────────────────
# Дамп, а не копия приложения: схема мигрирует при старте новой версии, отката миграций нет, и
# вернуть прошлую схему можно ТОЛЬКО из дампа. Снимаем до любой остановки контейнеров — на живой
# базе, пока всё работает.
backup_db() {
    if [ "$NO_BACKUP" -eq 1 ]; then
        warn "Дамп не снимаем — указан --no-backup. Убедитесь, что копия у вас есть: без неё откат после миграций невозможен."
        return 0
    fi
    mkdir -p backups
    DUMP="backups/pre-update-$CURRENT-to-$TARGET-$STAMP.dump"
    say "Снимаем дамп базы в $DUMP …"
    # mktemp, а не фиксированный путь в /tmp: скрипт обычно выполняют от root на общей машине, и
    # предсказуемое имя в общедоступном каталоге — это чужой симлинк, которому наш `>` обрежет файл.
    local err; err="$(mktemp)"
    if ! database_client "$1" pg_dump </dev/null > "$DUMP" 2>"$err"; then
        rm -f "$DUMP"
        local reason; reason="$(tail -5 "$err" 2>/dev/null)"; rm -f "$err"
        stop "$(printf 'Не удалось снять дамп базы:\n%s\n\nОбновление не начато — система работает на %s.' \
                "$reason" "$CURRENT")"
    fi
    rm -f "$err"
    [ -s "$DUMP" ] || { rm -f "$DUMP"; stop "Дамп получился пустым. Обновление не начато."; }
    say "Дамп готов: $DUMP ($(du -h "$DUMP" | cut -f1))."
}

# ── Файлы целевой версии ────────────────────────────────────────────────────────
fetch_release_files() {
    mkdir -p "$NEW_DIR"

    # Чистый файл версии качаем ВСЕГДА, даже когда разворачивать будем ваш merged: он станет
    # эталоном для следующего обновления. Эталоном merged-файл быть не может — тогда через версию
    # сравнение сойдётся, и ваши правки заменятся молча. Ровно тот отказ, ради которого остановка и
    # заводилась (поймано ревью).
    curl -fsSL "$RELEASE_URL/v$TARGET/docker-compose.yml" -o "$PRISTINE" \
        || stop "Не удалось скачать docker-compose.yml версии $TARGET."

    if [ "$COMPOSE_MERGED" -eq 1 ]; then
        [ -f "$NEW_DIR/docker-compose.yml" ] || stop \
            "Указан --compose-merged, но $NEW_DIR/docker-compose.yml нет. Запустите без ключа — скрипт скачает файл версии."
        local merged_for; merged_for="$(cat "$NEW_DIR/.version" 2>/dev/null || true)"
        [ "$merged_for" = "$TARGET" ] || stop "$(cat <<EOF
В $NEW_DIR/ лежат файлы версии ${merged_for:-неизвестной}, а обновляемся на $TARGET — развернуть их
значит потерять всё, что версии между ними добавили в compose (сервисы, тома, лимиты), причём молча.

Запустите без --compose-merged: скрипт скачает файлы $TARGET, покажет ваши правки, и перенесёте вы
их уже в свежий файл.
EOF
)"
        say "Берём $NEW_DIR/docker-compose.yml как есть: вы перенесли в него свои правки."
    else
        cp "$PRISTINE" "$NEW_DIR/docker-compose.yml"
        printf '%s\n' "$TARGET" > "$NEW_DIR/.version"
    fi

    curl -fsSL "$RELEASE_URL/v$TARGET/env.example" -o "$NEW_DIR/env.example" \
        || stop "Не удалось скачать env.example версии $TARGET."

    # Конфигурация хранилища — с 0.160.0 (issue #885). Compose монтирует её РЯДОМ С СОБОЙ
    # (`./garage.toml`), поэтому файл обязан лежать и в new/ (пока хранилище поднимают оттуда, при
    # переносе), и в рабочем каталоге. Нет файла — Docker создаёт на его месте КАТАЛОГ, и Garage
    # падает с «IO error: Is a directory»: сообщение, по которому причину не найти (поймано живым
    # прогоном обновления).
    #
    # Выпуски до 0.160.0 такого ассета не прикладывали — их отсутствие здесь не ошибка. Отличаем
    # «версия его не знает» от «не скачалось» по тому, нужен ли он ЦЕЛЕВОМУ compose.
    if grep -qE '^[[:space:]]*-[[:space:]]*\./garage\.toml:' "$NEW_DIR/docker-compose.yml"; then
        curl -fsSL "$RELEASE_URL/v$TARGET/garage.toml" -o "$NEW_DIR/garage.toml" \
            || stop "$(cat <<EOF
Не удалось скачать garage.toml версии $TARGET, а compose этой версии его требует: хранилище
монтирует конфигурацию рядом с собой. Без файла Docker создаст на его месте каталог, и хранилище
не поднимется. Ничего не менялось — система работает на $CURRENT.
EOF
)"
    fi
}

# ── Остановка 1: ваши правки в docker-compose.yml ───────────────────────────────
# Самый тихий отказ из §8, ставший громким. Заменив файл целиком, вы не получите НИКАКОЙ ошибки:
# при изменённом `name:` работающая система просто перестанет быть видна командам, а `up -d`
# поднимет рядом вторую, пустую установку (проверено на стенде). Поэтому сравниваем текущий файл с
# нетронутым файлом его версии — и при расхождении отдаём решение человеку.
check_compose_drift() {
    [ "$COMPOSE_MERGED" -eq 0 ] || return 0

    if [ ! -f "$RELEASE_REF" ]; then
        say "Эталона $RELEASE_REF нет (первый запуск скрипта) — скачиваем compose текущей версии $CURRENT для сравнения…"
        curl -fsSL "$RELEASE_URL/v$CURRENT/docker-compose.yml" -o "$RELEASE_REF" 2>/dev/null || {
            rm -f "$RELEASE_REF"
            stop "$(cat <<EOF
Не удалось скачать compose версии $CURRENT — сравнить ваш файл не с чем, а заменять его вслепую
нельзя: ваши правки (имя проекта, порты, лимиты, свои тома) исчезли бы без единой ошибки.

Сверьте сами и продолжите, когда решите:
  diff docker-compose.yml $NEW_DIR/docker-compose.yml
  # перенесите свои правки в $NEW_DIR/docker-compose.yml
  ./update.sh $TARGET --compose-merged
EOF
)"
        }
    fi

    if diff -q "$RELEASE_REF" docker-compose.yml >/dev/null 2>&1; then
        say "Ваш docker-compose.yml совпадает с файлом версии $CURRENT — замена безопасна."
        return 0
    fi

    # Полный diff кладём в файл, а на экран берём начало. Переносить правки человек будет по
    # нему: экранного обрезка на реально правленом compose не хватает (на 60 строк укладывается
    # версии две правок), а прокрутка терминала — не то место, где хранят единственный экземпляр
    # своих изменений (issue #859).
    local patch="compose-diff-$STAMP.patch"
    diff -u "$RELEASE_REF" docker-compose.yml > "$patch" || true

    stop "$(cat <<EOF
Ваш docker-compose.yml отличается от файла версии $CURRENT — в нём есть правки, и замена унесла бы
их молча. Слева — файл версии, справа — ваш:

$(sed 's/^/  /' "$patch" | head -60)

Полный список различий: $patch (выше — только его начало).

Перенесите свои правки в $NEW_DIR/docker-compose.yml (там уже лежит файл версии $TARGET) и
запустите снова:

  ./update.sh $TARGET --compose-merged
EOF
)"
}

# ── Остановка 2: переменные, которых у вас ещё нет ──────────────────────────────
# Новая версия добавляет переменные, и обновившись «только образами», вы получили бы новую
# настройку в её умолчании, не зная об этом.
#
# Раньше здесь стояла остановка на ЛЮБОЙ новой переменной, а обойти её позволял --accept-defaults.
# Себя она не оправдала: почти всегда вписать требовалось ровно то, что и так подставится, — и
# человек приучался обходить остановку не читая, включая тот единственный раз, когда она была по
# делу. Теперь ключ дописывается сам, но лишь при совпадении двух условий: у него ЕСТЬ умолчание в
# compose-файле И env.example предлагает РОВНО ЕГО. Тогда запись не меняет в поведении системы
# ничего — она делает видимым то, что и так действовало, а .env после обновления совпадает с .env
# свежей установки.
#
# Остановка осталась там, где она означает решение: ключ без умолчания (без него система не
# поднимется) и ключ, у которого образец расходится с умолчанием, — расхождение значит, что версия
# советует не то, что подставится, и выбирать здесь не скрипту (issue #859).

# Умолчание ключа в compose-файле: печатает значение и возвращает 0, если умолчание есть.
compose_default() {
    local raw
    raw="$(grep -oE "\\\$\{$1(:-|-)[^}]*\}" "$NEW_DIR/docker-compose.yml" | head -1 || true)"
    [ -n "$raw" ] || return 1
    raw="${raw#*-}"          # снимаем «${KEY:-» либо «${KEY-»: имя ключа дефиса не содержит
    raw="${raw%\}}"
    # Умолчание, внутри которого прячется другая переменная — ${ALLOWED_ORIGINS:-http://localhost:${WEB_PORT:-8080}} —
    # наш разбор обрезает на первой «}», и получается полстроки. Такой ключ считаем ключом БЕЗ
    # надёжного умолчания: спросить человека дешевле, чем вписать в .env мусор, да ещё и показать
    # его в сообщении как «то, что подставится» (поймано ревью PR #860).
    case "$raw" in *'$'*) return 1 ;; esac
    printf '%s' "$raw"
}

# Начало блока комментария над ключом в env.example — то, чем версия объясняет переменную. Именно
# НАЧАЛО, а не последние строки: у ближайших к ключу строк обрублено начало фразы, и подсказка
# читается как обрывок разговора.
key_comment() {
    awk -v key="$1" '
        /^[[:space:]]*#/ { block = block $0 "\n"; next }
        $0 ~ "^[[:space:]]*" key "[[:space:]]*=" { printf "%s", block; exit }
        { block = "" }' "$NEW_DIR/env.example" | head -4 || true
}

check_new_vars() {
    local new_keys missing=() k example def
    # `|| true` — по той же причине, что в do_gc: env.example без единой строки «КЛЮЧ=» (обрезанная
    # закачка, файл-заглушка) обрывал бы обновление здесь и молча.
    new_keys="$(env_keys "$NEW_DIR/env.example" || true)"
    for k in $new_keys; do
        grep -qE "^[[:space:]]*$k[[:space:]]*=" .env || missing+=("$k")
    done
    [ "${#missing[@]}" -gt 0 ] || return 0

    local ask=()
    for k in "${missing[@]}"; do
        # Ключи доступа к хранилищу человек не придумывает: скрипт генерирует их сам (см.
        # generate_secrets). Спрашивать их значило бы остановить обновление ради значения, у
        # которого нет осмысленного выбора, — и подтолкнуть вписать что попало, а формат у Garage
        # жёсткий: неверная длина секрета роняет хранилище на старте.
        case " ${GENERATED_KEYS[*]} " in *" $k "*) GENERATE+=("$k"); continue ;; esac
        example="$(env_get "$k" "$NEW_DIR/env.example")"
        if def="$(compose_default "$k")" && [ "$def" = "$example" ]; then
            AUTOFILL+=("$k")
        else
            ask+=("$k")
        fi
    done

    if [ "${#GENERATE[@]}" -gt 0 ]; then
        say "Значения хранилища ${GENERATE[*]} скрипт впишет сам: ключи случайные, имя бакета прежнее."
    fi

    if [ "${#AUTOFILL[@]}" -gt 0 ]; then
        say "Новые переменные ${AUTOFILL[*]} впишем в .env сами: образец предлагает ровно то, что подставилось бы и без них."
    fi
    [ "${#ask[@]}" -gt 0 ] || return 0

    local listing="" comment
    for k in "${ask[@]}"; do
        listing+="  $k"
        if def="$(compose_default "$k")"; then
            listing+="   ← образец предлагает «$(env_get "$k" "$NEW_DIR/env.example")», без строки подставится «$def»"
        else
            listing+="   ← без умолчания: без значения система не поднимется"
        fi
        listing+=$'\n'
        comment="$(key_comment "$k")"
        if [ -n "$comment" ]; then
            listing+="$(printf '%s\n' "$comment" | sed 's/^/      /')"$'\n'
        fi
    done

    stop "$(printf 'Версия %s добавила переменные, значение которых выбираете вы:\n\n%s\n%s' "$TARGET" "$listing" \
        "Впишите их в .env (образец с пояснениями — $NEW_DIR/env.example) и запустите снова.")"
}

# Дописываем новые переменные во ВРЕМЕННЫЙ .env — тот, что станет рабочим только после успешной
# загрузки образов. В рабочий файл раньше нельзя: оборвавшаяся загрузка оставила бы .env наполовину
# от новой версии, и понять это по файлам было бы уже нельзя. Та же причина, по которой за pull
# переехал APP_VERSION.
apply_autofill() {
    local env_new="$1" k comment
    [ "${#AUTOFILL[@]}" -gt 0 ] || return 0
    {
        printf '\n# Добавлено обновлением %s → %s. Значения взяты из env.example этой версии; они\n' "$CURRENT" "$TARGET"
        printf '# совпадают с умолчаниями compose-файла — то есть действовали и до этих строк.\n'
        for k in "${AUTOFILL[@]}"; do
            comment="$(key_comment "$k")"
            if [ -n "$comment" ]; then
                printf '%s\n' "$comment"
            fi
            printf '%s=%s\n' "$k" "$(env_get "$k" "$NEW_DIR/env.example")"
        done
    } >> "$env_new"
    say "Дописаны в .env: ${AUTOFILL[*]}"
}

# ── Ключи хранилища: генерируем, а не спрашиваем ────────────────────────────────
# Пишем во ВРЕМЕННЫЙ .env — по той же причине, что и autofill: рабочий файл трогаем только после
# успешной загрузки образов.
#
# Формат у Garage жёсткий и проверяется им на старте: идентификатор ключа — «GK» и 24
# шестнадцатеричных знака, секреты — ровно 64. Значение другой длины роняет хранилище с
# «Invalid RPC secret key: expected 32 bytes of random hex» — то есть система не поднимется.
# Проверено на живом контейнере, поэтому длины здесь литеральные, а не «примерно столько».
rand_hex() { head -c "$1" /dev/urandom | od -An -tx1 | tr -d ' \n'; }

generate_secrets() {
    local env_new="$1" k value
    [ "${#GENERATE[@]}" -gt 0 ] || return 0
    {
        printf '\n# Ключи хранилища, созданные обновлением %s → %s. Случайные и свои для этой\n' "$CURRENT" "$TARGET"
        printf '# установки; знание их даёт доступ ко ВСЕМ файлам системы.\n'
        for k in "${GENERATE[@]}"; do
            case "$k" in
                GARAGE_KEY_ID)      value="GK$(rand_hex 12)" ;;
                GARAGE_SECRET)      value="$(rand_hex 32)" ;;
                GARAGE_RPC_SECRET)  value="$(rand_hex 32)" ;;
                GARAGE_ADMIN_TOKEN) value="$(rand_hex 24)" ;;
                # Имя бакета НАСЛЕДУЕМ, а не берём из образца: данные переносятся в бакет с тем же
                # именем. Установка, где MINIO_BUCKET был не «bhs-crg», иначе получила бы пустое
                # хранилище рядом с полным — и выглядело бы это как успешное обновление.
                GARAGE_BUCKET)      value="$(env_get MINIO_BUCKET)"
                                    [ -n "$value" ] || value="$(env_get GARAGE_BUCKET "$NEW_DIR/env.example")" ;;
                *)                  value="$(rand_hex 32)" ;;
            esac
            printf '%s=%s\n' "$k" "$value"
        done
    } >> "$env_new"
    say "Значения хранилища вписаны в .env: ${GENERATE[*]} — ключи случайные, имя бакета прежнее"

}

# ── Самообновление скрипта ──────────────────────────────────────────────────────
# Не молча: скрипт версии N обновляет НА N+k, и если целевой релиз принёс другой update.sh —
# сегодняшний может не знать о шаге, который в той версии обязателен.

check_self_update() {
    local temporary
    temporary="$(mktemp)" || stop "Не удалось создать временный файл для проверки update.sh."
    if ! curl -fsSL --max-time 60 "$RELEASE_URL/v$TARGET/update.sh" -o "$temporary" ||
        [ ! -s "$temporary" ] || ! grep -Fxq "MIGRATION_SNAPSHOT_FORMAT=$MIGRATION_SNAPSHOT_FORMAT" "$temporary"; then
        rm -f -- "$temporary"
        stop "Не подтверждён совместимый update.sh для $TARGET. Проверьте выпуск и доступ к GitHub (§8.1 DEPLOYMENT.md)."
    fi
    if ! cmp -s "$temporary" "$SELF"; then
        rm -f -- "$temporary"
        stop "В релизе $TARGET другой совместимый update.sh. Установите скрипт целевого выпуска по §8.1 DEPLOYMENT.md и повторите обновление."
    fi
    rm -f -- "$temporary"
}

# ── --check: есть ли выпуск новее ───────────────────────────────────────────────
# Ничего не меняет и не требует Docker: это команда для cron и мониторинга консольных установок, а
# не для обновления. Ответ несут КОДЫ ВЫХОДА (0 — есть, 3 — нет, 1 — спросить не удалось), потому
# что читать её будет скрипт: «не удалось спросить» и «обновлений нет» для него обязаны различаться,
# иначе оборвавшаяся сеть неделями выглядит как «вы на последней версии».
latest_release() {
    curl -fsSL -o /dev/null -w '%{url_effective}' --max-time 20 \
        "https://github.com/$REPO/releases/latest" 2>/dev/null | sed -nE 's#.*/tag/v?([^/]+)$#\1#p'
}

do_check() {
    [ -f .env ] || stop \
        "В текущем каталоге нет .env. Запускайте из каталога установки; в клоне репозитория это deploy/."
    CURRENT="$(env_get APP_VERSION)"
    [ -n "$CURRENT" ] || stop "В .env не задан APP_VERSION — не с чем сравнивать."

    # `|| true` здесь обязателен. Без него неудача curl (нет сети, DNS молчит) под errexit
    # обрывала бы скрипт ПРЯМО ЗДЕСЬ — с кодом curl и без единого слова, потому что его
    # собственное сообщение заглушено. Обещанный код 1 и объяснение строкой ниже не выполнялись бы
    # НИКОГДА: ровно та остановка-которая-не-срабатывает, от которой скрипт бережёт человека
    # (поймано ревью PR #860, воспроизведено: код 6, пустой вывод).
    local latest; latest="$(latest_release || true)"
    [ -n "$latest" ] || stop "Не удалось узнать последний выпуск: до github.com не достучаться."

    if version_gt "$latest" "$CURRENT"; then
        say "Есть обновление: $CURRENT → $latest."
        say "  ./update.sh $latest"
        exit 0
    fi
    # Молчим, когда никто не смотрит. cron шлёт письмо на ЛЮБОЙ вывод, и еженедельное «новее
    # ничего нет» приучило бы не читать эти письма — включая то единственное, где сказано про
    # выпуск. Человеку в терминале отвечаем словами, скрипту — кодом 3.
    if [ -t 1 ]; then say "Установлена версия $CURRENT, новее ничего нет."; fi
    exit 3
}

# ── --gc: старые образы наших версий ────────────────────────────────────────────
# Каждое обновление оставляет на хосте прежние api и web (вместе под 500 МБ), и сами они не
# исчезают. Убираем ТОЛЬКО свои образы: `docker image prune -a` снёс бы заодно postgres, minio и
# ollama — образы, за которые потом заплатишь простоем на следующем старте. Без --yes команда
# ничего не удаляет: показать, что уйдёт, дешевле, чем объяснять, почему ушло.
do_gc() {
    command -v docker >/dev/null 2>&1 || stop "Docker не найден."
    [ -f docker-compose.yml ] || stop \
        "В текущем каталоге нет docker-compose.yml. Запускайте из каталога установки; в клоне репозитория это deploy/."
    [ -f .env ] || stop \
        "В текущем каталоге нет .env — непонятно, какая версия развёрнута, а значит и какие образы нужны сейчас. Запускайте из каталога установки."

    local repos
    # Берём образы ПРИЛОЖЕНИЯ (`bhs.crg-*`), а не всё, что лежит на ghcr.io. Разница появилась с
    # issue #882: там в наш реестр переехала копия MinIO, у которой upstream архивирован. Прежний
    # отбор «любой ghcr.io» посчитал бы её нашей, а тег `RELEASE.…` никогда не равен APP_VERSION —
    # то есть хранилище стало бы кандидатом на удаление, и спасал бы его только запущенный
    # контейнер. После `docker compose down` образ хранилища ушёл бы молча, а строка ниже про
    # «чужие образы не трогаем» врала бы в лицо.
    #
    # `|| true`: grep без совпадений возвращает 1, и под errexit скрипт молча вышел бы прямо здесь
    # вместо объяснения строкой ниже (поймано ревью PR #860).
    repos="$(grep -oE 'image:[[:space:]]*ghcr\.io/[^:[:space:]]*bhs\.crg-[^:[:space:]]*' docker-compose.yml | sed -E 's/^image:[[:space:]]*//' | sort -u || true)"
    [ -n "$repos" ] || stop \
        "В docker-compose.yml нет образов BHS.CRG (ghcr.io/…/bhs.crg-*) — чистить нечего. Сторонние образы (postgres, minio, ollama) эта команда не трогает, даже нашу копию хранилища в ghcr.io."

    local current in_use
    current="$(env_get APP_VERSION)"
    # Без номера версии удалять нельзя, и это не формальность: пустая строка делает кандидатом
    # КАЖДЫЙ образ, включая развёрнутый прямо сейчас, — «${img##*:}» не равен пустой строке
    # никогда. Единственной защитой остаётся список занятых, а после `docker compose down` он пуст,
    # и `--gc --yes` унёс бы образы работающей версии, отчитавшись, что она их «не касается»
    # (поймано ревью PR #860).
    [ -n "$current" ] || stop \
        "В .env не задан APP_VERSION — непонятно, какие образы нужны сейчас. Впишите текущую версию и повторите."
    # Занятые считаем по ВСЕМ контейнерам, включая остановленные: остановленный контейнер прежней
    # версии — это готовый откат, и снести образ из-под него значит отобрать откат молча. Не сумели
    # спросить — отказываем: пустой список «занятых» от неотвечающего демона выглядит ровно как
    # «ничем не занято», а разницу оплатит человек.
    in_use="$(docker ps -a --format '{{.Image}}' | sort -u)" || stop \
        "Docker не отвечает — не спросить, какие образы заняты контейнерами. Без этого ответа удалять нельзя."

    head2 "Образы BHS.CRG, которых текущая версия не касается"
    local victims=() repo img size
    for repo in $repos; do
        while IFS='|' read -r img size; do
            [ -n "$img" ] || continue
            case "$img" in *:'<none>') continue ;; esac
            [ "${img##*:}" != "$current" ] || continue
            if printf '%s\n' "$in_use" | grep -qxF "$img"; then continue; fi
            victims+=("$img")
            say "  $img   $size"
        done < <(docker images --format '{{.Repository}}:{{.Tag}}|{{.Size}}' "$repo" 2>/dev/null)
    done

    if [ "${#victims[@]}" -eq 0 ]; then
        say "  (пусто: всё, что есть на хосте, — либо версии ${current:-текущей}, либо занято контейнерами)"
        return 0
    fi

    say ""
    if [ "$YES" -eq 0 ]; then
        say "Ничего не удалено — команда только показывает. Удалить эти ${#victims[@]}:"
        say "  ./update.sh --gc --yes"
        say ""
        say "Откату это не помешает: образ прежней версии docker compose скачает заново — были бы .env.prev-* и дамп."
        return 0
    fi
    docker image rm "${victims[@]}" \
        || warn "Часть образов удалить не удалось — обычно на них ссылается контейнер вне этой установки."
    say ""
    say "Готово."
}

# ── Перенос файлов в новое хранилище ────────────────────────────────────────────
# Единственная фаза обновления, которая ДВИГАЕТ ДАННЫЕ. Устроена так, чтобы каждый её шаг можно
# было бросить: прежнее хранилище не изменяется вовсе, том его остаётся на месте, и до самого
# конца система возвращается на прежнюю версию простым `up -d`.
#
# ПОЧЕМУ ПРИЛОЖЕНИЕ ОСТАНАВЛИВАЕТСЯ. `mc mirror` идёт по каталогу один раз. Файл, записанный
# приложением после того, как зеркало прошло его каталог, в копию не попадёт — а обновление
# отчитается об успехе, потому что сверка сойдётся: он появился уже после неё. Потеря была бы
# тихой и обнаружилась бы через недели, когда кто-то откроет документ. Простой на минуты дешевле.
#
# ПОЧЕМУ СВЕРКА ЗДЕСЬ, А НЕ СОВЕТОМ В ИНСТРУКЦИИ. «Перенесите и проверьте» означает, что проверку
# сделает тот, кто помнит про неё в шесть вечера на боевом сервере. Здесь она — часть фазы, и её
# провал останавливает обновление до подмены файлов.
mirror_blobs() {
    local net="$1" mc_image="$2" src_key="$3" src_secret="$4" src_bucket="$5" \
          dst_key="$6" dst_secret="$7" dst_bucket="$8" mode="$9"
    # ⚠️ СВЕРЯЕМ СОСТАВОМ И РАЗМЕРАМИ, А НЕ `mc diff`. Соблазн взять готовую команду велик, но она
    # отвечает не на тот вопрос: `mc diff` считает объекты различными, если различается ВРЕМЯ, — а
    # `mc mirror` время не выравнивает, копия всегда новее оригинала. Проверено на живом стенде:
    # у объекта совпадают размер, ETag и content-type, различается одна дата, и `mc diff` метит его
    # знаком «!». В прямую сторону это молчит случайно (оригинал старше копии), а на возврате
    # сверка находила расхождение в КАЖДОМ объекте — то есть откат был бы невозможен.
    #
    # Сверяем списками «размер + путь» с обеих сторон. Время в них не входит вовсе.
    # Значения передаём ПЕРЕМЕННЫМИ ОКРУЖЕНИЯ, а не подстановкой в текст скрипта: пароль
    # хранилища выбирал администратор, и апостроф в нём разорвал бы кавычки — отказ пришёл бы как
    # «перенос не сошёлся», то есть указывал бы на данные вместо кавычек (найдено ревью).
    docker run --rm --network "$net" --entrypoint /bin/sh \
        -e SRC_KEY="$src_key" -e SRC_SECRET="$src_secret" -e SRC_BUCKET="$src_bucket" \
        -e DST_KEY="$dst_key" -e DST_SECRET="$dst_secret" -e DST_BUCKET="$dst_bucket" \
        -e MODE="$mode" "$mc_image" -c '
        set -e
        mc alias set minio http://minio:9000 "$SRC_KEY" "$SRC_SECRET" >/dev/null
        mc alias set garage http://garage:3900 "$DST_KEY" "$DST_SECRET" >/dev/null
        if [ "$MODE" = mirror ]; then
            from=minio/$SRC_BUCKET; to=garage/$DST_BUCKET
        else
            from=garage/$DST_BUCKET; to=minio/$SRC_BUCKET
        fi
        # `--overwrite`: без него mirror ПРОПУСКАЕТ объект, если в приёмнике он новее (проверено
        # на стенде). Для отката это означало бы, что вернувшаяся установка получает не то
        # состояние, которое ей вернули, а смесь. `--retry` — потому что обрыв одного объекта из
        # тысяч не повод начинать всё заново.
        mc mirror --quiet --overwrite --retry "$from" "$to"

        # Поля `mc ls --recursive`: [дата, время, UTC], размер, класс, путь — отсюда 4 и 6-.
        mc ls --recursive "$from" > /tmp/from.raw
        mc ls --recursive "$to" > /tmp/to.raw
        tr -s " " < /tmp/from.raw | cut -d" " -f4,6- | sort > /tmp/from.lst
        tr -s " " < /tmp/to.raw   | cut -d" " -f4,6- | sort > /tmp/to.lst
        echo "объектов: было $(wc -l < /tmp/from.lst), стало $(wc -l < /tmp/to.lst)"

        # Проверяем ОДНОСТОРОННЕ: каждый объект источника есть в приёмнике с тем же размером.
        # Симметричная разность здесь неверна, и это не придирка: после перехода приложение УДАЛЯЕТ
        # блобы (удалённый комплект, пересозданный шаблон, заменённый набор данных). При возврате
        # такие объекты остаются в MinIO, но их уже нет в Garage — симметричная проверка считала бы
        # это расхождением и блокировала откат НАВСЕГДА, хотя терять нечего (найдено ревью).
        comm -23 /tmp/from.lst /tmp/to.lst > /tmp/lost.lst
        lost_n=$(wc -l < /tmp/lost.lst)
        extra_n=$(comm -13 /tmp/from.lst /tmp/to.lst | wc -l)
        echo "не перенеслось: $lost_n; лишних в приёмнике: $extra_n"
        if [ "$lost_n" != 0 ]; then
            echo "СВЕРКА НАШЛА ПОТЕРИ, первые из них:"
            head -10 /tmp/lost.lst
            exit 1
        fi
    '
}

# Compose-модель даёт имя сети. Проверяем, что нужный сервис в самом деле
# подключён к ней, прежде чем пускать туда временный контейнер с клиентом S3.
storage_on_network() {
    local service="$1" net="$2" cid; shift 2
    cid="$(compose "$@" ps -q "$service")" && [ -n "$cid" ] &&
        docker inspect -f '{{json .NetworkSettings.Networks}}' "$cid" |
        jq -e --arg net "$net" 'has($net)' >/dev/null
}

install_garage_config() {
    [ -f "$NEW_DIR/garage.toml" ] || return 0
    if [ -f garage.toml ] && ! cmp -s garage.toml "$NEW_DIR/garage.toml"; then
        replace_config garage.toml "garage.toml.prev-$STAMP"
        say "Конфигурация хранилища заменена файлом версии; прежняя сохранена: garage.toml.prev-$STAMP"
    fi
    if ! cmp -s "$NEW_DIR/garage.toml" garage.toml; then
        cp -T -- "$NEW_DIR/garage.toml" garage.toml || stop "Не удалось установить garage.toml. Проверьте, что этот путь свободен или указывает на обычный файл."
    fi
}

migrate_blobs() {
    local env_new="$1" source_model="$2" target_model="$3"
    crosses_storage || return 0

    head2 "Переносим файлы в новое хранилище"

    local mc_image old_storage new_storage net
    local -a source destination
    mc_image="$(mc_image_of docker-compose.yml)" && [ -n "$mc_image" ] &&
        old_storage="$(storage_settings minio:9000 "$source_model")" &&
        new_storage="$(storage_settings garage:3900 "$target_model")" &&
        net="$(compose_route "$source_model" minio "$target_model" garage)" && storage_on_network minio "$net" ||
        stop "Не удалось подтвердить настройки бакетов API и общую сеть для переноса MinIO → Garage."
    mapfile -t source < <(jq -r '.[]' <<< "$old_storage")
    mapfile -t destination < <(jq -r '.[]' <<< "$new_storage")

    # При --project-directory bind Garage указывает на корень установки.
    # На первом переходе файл нужен ещё до запуска garage-init. Старый MinIO
    # этот файл не использует, а последующее переключение не перезапишет его повторно.
    [ -f "$NEW_DIR/garage.toml" ] || stop "Нет garage.toml целевого выпуска."
    install_garage_config

    # Приложение — вниз. Хранилище и база остаются: из первого читает mc, вторая просто не при чём.
    say "Останавливаем приложение на время переноса…"
    compose stop api web >/dev/null 2>&1 || true

    say "Поднимаем новое хранилище…"
    compose --project-directory "$PWD" -f "$NEW_DIR/docker-compose.yml" "${OVERRIDE_ARGS[@]}" --env-file "$env_new" up -d garage-init >/dev/null 2>&1 || true
    # Код инициализации берём через `docker wait`, а НЕ `docker compose wait`: последняя команда
    # появилась только в Compose 2.22, а инструкция объявляет нижней границей Docker Engine 24 —
    # он приезжает с Compose 2.18–2.21. Там `compose wait` отвечает «unknown docker command», и
    # обновление вставало бы с диагнозом «инициализация завершилась с ошибкой» — при исправной
    # инициализации (найдено ревью). `docker wait` есть везде.
    local init_cid init_code
    init_cid="$(compose --project-directory "$PWD" -f "$NEW_DIR/docker-compose.yml" "${OVERRIDE_ARGS[@]}" --env-file "$env_new" ps -aq garage-init 2>/dev/null | head -1)"
    init_code="$([ -n "$init_cid" ] && docker wait "$init_cid" 2>/dev/null || echo 1)"
    if [ "${init_code:-1}" != 0 ]; then
        compose up -d >/dev/null 2>&1 || true
        stop "$(cat <<EOF
Новое хранилище не удалось подготовить: инициализация (garage-init) завершилась с ошибкой.

Рабочие Compose и .env сохранены, система поднята обратно на $CURRENT. Посмотрите причину:
  docker compose --project-directory . -f $NEW_DIR/docker-compose.yml ${OVERRIDE_ARGS[*]} --env-file $env_new logs garage-init
EOF
)"
    fi

    # Только в целевом Compose объявлен сервис garage.
    storage_on_network garage "$net" --project-directory "$PWD" -f "$NEW_DIR/docker-compose.yml" "${OVERRIDE_ARGS[@]}" --env-file "$env_new" || {
        compose up -d >/dev/null 2>&1 || true
        stop "Garage недоступен в сети $net — переносить файлы некуда. Система поднята обратно на $CURRENT."
    }

    # Вывод придерживаем: `mc mirror` печатает строку на КАЖДЫЙ файл, и на боевой библиотеке это
    # тысячи строк, в которых тонет единственно важное — сошлась ли сверка. При отказе показываем
    # хвост: там причина.
    say "Копируем файлы (прежнее хранилище не изменяется)…"
    local out
    if ! out="$(mirror_blobs "$net" "$mc_image" "${source[@]}" "${destination[@]}" mirror 2>&1)"; then
        printf '%s\n' "$out" | tail -20 >&2
        compose --project-directory "$PWD" -f "$NEW_DIR/docker-compose.yml" "${OVERRIDE_ARGS[@]}" --env-file "$env_new" stop garage >/dev/null 2>&1 || true
        compose up -d >/dev/null 2>&1 || true
        stop "$(cat <<EOF
Перенос файлов не сошёлся — число объектов или их содержимое различаются. Обновление остановлено
ДО подмены файлов: система поднята обратно на $CURRENT, прежнее хранилище не изменялось.

Повторите обновление (перенос продолжится с того места, где оборвался) или перенесите файлы
вручную по §8.7 DEPLOYMENT.md.
EOF
)"
    fi
    # Две последние строки — это и есть сверка: сколько объектов было и стало, сколько расхождений.
    printf '%s\n' "$out" | tail -2 | sed 's/^/  /'
    say "Файлы перенесены и сверены."
}

# ── Загрузка образов ────────────────────────────────────────────────────────────
# Три попытки, а не одна: обрыв связи с реестром — самый вероятный сбой всей процедуры, а стоит
# повтор здесь ровно ничего. Отказ безопасен (рабочие файлы ещё не тронуты), но пуст: человек
# повторяет команду с начала, заново снимая дамп. Уже загруженные слои остаются на хосте, поэтому
# повтор продолжает с того места, где оборвалось, а не начинает сначала.
pull_images() {
    local env_new="$1" attempt=1
    while :; do
        compose --project-directory "$PWD" -f "$NEW_DIR/docker-compose.yml" "${OVERRIDE_ARGS[@]}" --env-file "$env_new" pull && return 0
        [ "$attempt" -ge 3 ] && return 1
        warn "Загрузка образов оборвалась (попытка $attempt из 3). Повторяем через 15 с…"
        sleep 15
        attempt=$((attempt + 1))
    done
}

# ── Обновление ──────────────────────────────────────────────────────────────────
do_update() {
    preflight_common
    [ -n "$TARGET" ] || { usage >&2; stop "Не указана версия. Список выпусков: https://github.com/$REPO/releases"; }

    version_id "$TARGET" && version_id "$CURRENT" || stop "Укажите номер выпуска в формате X.Y.Z."
    [ ! -e "$ROLLBACK_STATE" ] || stop "Откат не завершён. Повторите --rollback или восстановите установку и выполните --abort-rollback ВЕРСИЯ."
    compose_overrides
    resolve_pending_transition

    head2 "Обновление $CURRENT → $TARGET"

    [ "$TARGET" != "$CURRENT" ] || stop "В .env уже указана версия $TARGET — обновлять не на что."
    version_gt "$TARGET" "$CURRENT" || stop "$(cat <<EOF
$TARGET ниже текущей $CURRENT — это не обновление, а откат, и так он не делается: старая версия не
обязана понимать мигрировавшую схему. Пока миграции не применились — ./update.sh --rollback;
после — восстановление дампа с пересозданием базы (§9 DEPLOYMENT.md).
EOF
)"

    curl -fsIL --max-time 20 "$RELEASE_URL/v$TARGET/docker-compose.yml" -o /dev/null 2>/dev/null || stop \
        "Выпуска $TARGET нет или до github.com не достучаться. Список: https://github.com/$REPO/releases"

    check_project_visible
    check_postgres_major
    check_self_update
    local source_model source_db target_model
    source_model="$(compose_model)" || stop "Не удалось прочитать действующий Compose."
    if ! source_db="$(database_settings "$source_model")"; then
        if [ "$FORCE" -ne 1 ] || [ "$NO_BACKUP" -ne 1 ]; then
            stop "Подключение API к PostgreSQL не подтверждено. Проверьте конфигурацию перед проверкой задач и созданием дампа."
        fi
        warn "Подключение API к PostgreSQL не подтверждено. При --force и --no-backup эта попытка обновления останется без штатного отката."
    fi
    if [ -n "$source_db" ]; then
        check_jobs "$source_db"
    fi
    fetch_release_files
    # ПОСЛЕ fetch_release_files, и это принципиально: проверка смотрит на файл ЦЕЛЕВОЙ версии —
    # понять, меняется ли хранилище, иначе не из чего. Стояла выше и не срабатывала никогда:
    # new/docker-compose.yml к тому моменту ещё не скачан, `crosses_storage` отвечал «нет», и
    # предполёт (место, предупреждение о простое) молча пропускался — на первом запуске всегда,
    # а на повторном срабатывал, потому что new/ оставался от прошлой попытки. Найдено ревью.
    check_storage_migration
    check_compose_drift
    check_new_vars
    legacy_notes
    backup_db "$source_db"

    # Предполёт на ВРЕМЕННОМ .env: APP_VERSION в рабочий файл пишем только после успешного pull.
    # Иначе оборвавшаяся загрузка оставила бы .env с новой версией при старых образах — состояние,
    # в котором `up -d` уже нельзя выполнить, а понять это по файлам нельзя.
    head2 "Предполётная проверка"
    local env_new=".env.$TARGET.$STAMP"
    if grep -qE '^[[:space:]]*APP_VERSION[[:space:]]*=' .env; then
        # Меняем ЗНАЧЕНИЕ, а не строку целиком: если рядом стоял комментарий («# поставили вручную
        # тогда-то»), он про эту установку, и стирать его при обновлении незачем.
        sed -E "s|^([[:space:]]*APP_VERSION[[:space:]]*=)[^#]*|\1$TARGET  |" .env > "$env_new"
    else
        cp .env "$env_new"; printf '\nAPP_VERSION=%s\n' "$TARGET" >> "$env_new"
    fi

    apply_autofill "$env_new"
    generate_secrets "$env_new"

    target_model="$(compose_model --project-directory "$PWD" -f "$NEW_DIR/docker-compose.yml" "${OVERRIDE_ARGS[@]}" --env-file "$env_new")" || {
        rm -f "$env_new"
        stop "Compose-файл версии $TARGET не разбирается с вашим .env. Система работает на $CURRENT."
    }
    say "Compose-файл разобран."

    say "Загружаем образы $TARGET (система пока работает на $CURRENT)…"
    pull_images "$env_new" || {
        rm -f "$env_new"
        stop "Не удалось загрузить образы (три попытки). Ничего не менялось — система работает на $CURRENT."
    }

    # Точка невозврата пройдена в безопасную сторону: образы на хосте, файлы проверены. Только
    # теперь трогаем рабочие файлы — и прежние сохраняем С ДАТОЙ, чтобы второй запуск не затёр то,
    # на что откатываться.
    head2 "Переключаем версию"
    save_migrations_snapshot "$source_db"

    replace_config docker-compose.yml "docker-compose.yml.prev-$STAMP"
    replace_config .env ".env.prev-$STAMP"
    say "Прежние файлы сохранены: docker-compose.yml.prev-$STAMP, .env.prev-$STAMP"

    # Файлы переносим ДО подмены compose и .env: пока рабочие файлы прежние, отказ переноса
    # возвращает систему на текущую версию одной командой `up -d`, а не разбором полусостояния.
    write_transition "$env_new"
    migrate_blobs "$env_new" "$source_model" "$target_model"

    replace_config ".update-compose-$STAMP" docker-compose.yml
    cp "$PRISTINE" "$RELEASE_REF"   # эталон — ЧИСТЫЙ файл версии, см. fetch_release_files
    install_garage_config
    cp "$NEW_DIR/env.example" .env.example
    replace_config ".update-env-$STAMP" .env
    activate_transition "$STAMP"
    rm -f -- "$env_new"

    # `up -d` под присмотром, а не «как получится»: он отвечает ошибкой в самом частом сценарии
    # неудачи — web ждёт api по healthcheck (20 с + 30×10 с), и неудавшаяся миграция роняет команду
    # минут через пять. Без этой обёртки set -e обрывал бы скрипт молча — ровно там, где обещаны
    # журнал и подсказка про откат (поймано ревью).
    compose up -d || update_failed "Контейнеры новой версии не поднялись."

    head2 "Проверка"
    if wait_for_version "$TARGET"; then
        say "API ответил версией $TARGET."
        verify_mobile "$TARGET"
        compose ps
        say ""
        say "Готово: $CURRENT → $TARGET."
        [ "$NO_BACKUP" -eq 1 ] || say "Дамп перед обновлением: $DUMP"
        say "Прежние файлы: docker-compose.yml.prev-$STAMP, .env.prev-$STAMP"
    else
        update_failed "Система не ответила версией $TARGET."
    fi
}

# Единственное место, где система УЖЕ переключена, а результат неизвестен. Отсюда человек должен
# уйти с причиной и следующим шагом, а не с кодом возврата docker.
update_failed() {
    warn "$1 Последние строки журнала api:"
    compose logs --tail=50 api || true
    stop "$(cat <<EOF
Обновление до $TARGET не подтвердилось.

Частые причины видны в журнале выше: не хватило переменной окружения или оборвалась миграция.
Пока миграции не применились, вернуть прежнюю версию можно одной командой (скрипт сам проверит
это по базе и откажет, если поздно):

  ./update.sh --rollback

Если миграции применились — только восстановление дампа с пересозданием базы (§9):
${DUMP:-снятый вами дамп}
EOF
)"
}

if [ "$CHECK" -eq 1 ]; then
    do_check
elif [ "$VERIFY_MOBILE" -eq 1 ]; then
    preflight_common
    verify_mobile "$CURRENT"
elif [ "$GC" -eq 1 ]; then
    do_gc
elif [ "$ROLLBACK" -eq 1 ]; then
    [ -z "$TARGET" ] || stop "--rollback не сочетается с номером версии: откат идёт на ту версию, что сохранена в .env.prev-*."
    lock_installation
    do_rollback
elif [ "$ABORT_ROLLBACK" -eq 1 ]; then
    version_id "$TARGET" && [ $((FORCE + NO_BACKUP + COMPOSE_MERGED)) -eq 0 ] ||
        stop "Укажите восстановленный выпуск: --abort-rollback ВЕРСИЯ."
    lock_installation
    abort_rollback
else
    lock_installation
    do_update
fi
