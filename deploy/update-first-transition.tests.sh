
echo '── общий источник снимка, задач и дампа ──'
begin_case effective-database-operations
printf 'POSTGRES_DB=from_file\n' >> .env
EFFECTIVE_POSTGRES_DB='dbname=other'
db_settings="$(database_settings "$(compose_model)")"
check 'буквальное имя БД успешно проверено и передано по stdin' 0 "$(run_e check_jobs "$db_settings")"
check 'дамп снимается из эффективной базы API' 0 "$(run_e backup_db "$db_settings")"
check 'снимок снимается из эффективной базы API' 0 "$(run_e migrations_snapshot read "$db_settings")"
check 'все три команды получают одно буквальное имя' \
    $'jobs:dbname=other\ndump:dbname=other\nhistory:dbname=other' "$(cat db-calls)"
unset EFFECTIVE_POSTGRES_DB

for field in EFFECTIVE_API_COMMAND EFFECTIVE_API_ENTRYPOINT; do
    begin_case "unverified-$field"
    printf -v "$field" '%s' '--ConnectionStrings:Postgres=Host=postgres;Database=another'
    check "$field делает выбор БД API неподтверждённым" 0 "$(
        db="$(database_settings "$(compose_model)")"; [ -z "$db" ]; echo $?)"
    new_transition
    use_target_files
    activate_transition "$STAMP"
    check 'нет штатного отката по непроверенному подключению' 1 "$(run_e do_rollback)"
    check 'прежний API не запустился' 0 "$(unchanged_target)"
    unset "$field"
done

echo
echo '── маршрут PostgreSQL и журнал, который видит EF ──'
begin_case postgres-host-override
EFFECTIVE_API_EXTRA_HOST=static.example:192.0.2.10
check 'независимая запись extra_hosts разрешена' 0 "$(run_e database_settings "$(compose_model)")"
EFFECTIVE_API_EXTRA_HOST=PoStGrEs.=192.0.2.10
new_transition
use_target_files
activate_transition "$STAMP"
check 'подменённый маршрут API оставляет переход без снимка' 0 "$([ ! -e "migrations.prev-$STAMP" ]; echo $?)"
check 'откат после подмены маршрута API запрещён' 1 "$(run_e do_rollback)"
check 'прежний API не запустился' 0 "$(unchanged_target)"
unset EFFECTIVE_API_EXTRA_HOST
EFFECTIVE_NETWORK_ALIAS=postgres
check 'другой сервис с алиасом postgres делает маршрут неясным' 4 "$(run_e database_settings "$(compose_model)")"
unset EFFECTIVE_NETWORK_ALIAS

begin_case competing-postgres-settings
for alias in APIHUBCONNSTR DOCDBCONNSTR EVENTHUBCONNSTR NOTIFICATIONHUBCONNSTR REDISCACHECONNSTR SERVICEBUSCONNSTR; do
    EFFECTIVE_MODEL_PATCH="$(jq -cn --arg key "${alias}_Postgres" '{services:{api:{environment:{($key):"Host=elsewhere"}}}}')"
    check "дополнительный ключ $alias не даёт подтвердить базу API" 4 "$(run_e database_settings "$(compose_model)")"
done
unset EFFECTIVE_MODEL_PATCH
EFFECTIVE_RELEASE_PATCHES='{"3.6.12":{"services":{"POSTGRES":{"networks":{"default":null}}}}}'
installed_case duplicate-postgres-service
check 'имя соседнего сервиса POSTGRES блокирует откат' 1 "$(run_e do_rollback)"
check 'отказ по маршруту до остановки API' 0 "$([ ! -e stopped ]; echo $?)"
unset EFFECTIVE_RELEASE_PATCHES

EFFECTIVE_RELEASE_PATCHES='{"3.6.11":{"services":{"postgres":{"environment":{"PGDATA":"/pg/old"}}}},
                            "3.6.12":{"services":{"postgres":{"environment":{"PGDATA":"/pg/new"}}}}}'
installed_case changed-pgdata
check 'совпавшие журналы в разных PGDATA не разрешают откат' 1 "$(run_e do_rollback)"
check 'отказ по PGDATA до остановки API' 0 "$([ ! -e stopped ]; echo $?)"
check 'активные файлы преждевременно не заменены' 0 "$(unchanged_target)"
unset EFFECTIVE_RELEASE_PATCHES
EFFECTIVE_MODEL_PATCH='{"services":{"postgres":{"environment":{"PGDATA":"/pg/same"}}}}'
installed_case unchanged-pgdata
check 'при одинаковом PGDATA и журналах штатный откат проходит' 0 "$(run_e do_rollback)"
for startup in '{"command":["postgres","-D","/pg/new"]}' \
               '{"command":["postgres","-c","data_directory=/pg/new"]}' '{"entrypoint":["wrapper"]}'; do
    EFFECTIVE_MODEL_PATCH='{"services":{"postgres":'"$startup"'}}'
    check "нестандартная команда PostgreSQL отклонена: $startup" 4 "$(run_e database_settings "$(compose_model)")"
done
unset EFFECTIVE_MODEL_PATCH

EFFECTIVE_RELEASE_PATCHES='{"3.6.12":{"services":{"api":{"extra_hosts":{"GaRaGe.":"192.0.2.10"}}}}}'
installed_case storage-override-garage minio
check 'откат с подменой Garage через extra_hosts запрещён' 1 "$(run_e do_rollback)"
check 'зеркалирование не запустилось, целевой Compose остался на месте' 0 "$([ ! -e copies ] && [ "$(unchanged_target)" = 0 ]; echo $?)"
TARGET=3.6.12
check 'прекращение с подменой Garage запрещено' 1 "$(run_e abort_rollback)"
check 'прекращение оставило запись отката открытой' 0 "$([ -f "$ROLLBACK_STATE" ]; echo $?)"
unset EFFECTIVE_RELEASE_PATCHES

begin_case storage-environment-aliases
for alias in 'BlobStorage:Bucket' BLOBSTORAGE__BUCKET blobstorage__endpoint \
             'BlobStorage:AccessKey' 'BlobStorage:SecretKey' 'DOTNET_BlobStorage__UseSSL'; do
    EFFECTIVE_MODEL_PATCH="$(jq -cn --arg key "$alias" '{services:{api:{environment:{($key):"alternate"}}}}')"
    check "дополнительный ключ S3 $alias отклоняется" 5 "$(run_e storage_settings garage:3900 "$(compose_model)")"
done
unset EFFECTIVE_MODEL_PATCH
check 'штатные ключи S3 подтверждаются' 'test-objects-garage' "$(
    storage_settings garage:3900 "$(compose_model)" | jq -r '.[2]')"

EFFECTIVE_RELEASE_PATCHES='{"3.6.12":{"services":{"api":{"environment":{"BlobStorage:Bucket":"alternate"}}}}}'
installed_case storage-ambiguous-bucket minio
check 'два имени бакета Garage блокируют откат' 1 "$(run_e do_rollback)"
check 'копирование не запустилось, рабочие файлы на месте' 0 "$([ ! -e copies ] && [ "$(unchanged_target)" = 0 ]; echo $?)"
TARGET=3.6.12
check 'неоднозначный бакет блокирует прекращение отката' 1 "$(run_e abort_rollback)"
check 'при отказе запись отката остаётся открытой' 0 "$([ -f "$ROLLBACK_STATE" ]; echo $?)"
unset EFFECTIVE_RELEASE_PATCHES
check 'после восстановления однозначной настройки прекращение отката проходит' 0 "$(run_e abort_rollback)"

EFFECTIVE_RELEASE_PATCHES='{"3.6.11":{"services":{"GARAGE":{"networks":{"default":null}}}}}'
installed_case storage-duplicate-other-release minio
check 'имя GARAGE из другого выпуска блокирует зеркалирование' 1 "$(run_e do_rollback)"
check 'при конфликте имён зеркалирование не запустилось' 0 "$([ ! -e copies ]; echo $?)"
unset EFFECTIVE_RELEASE_PATCHES

installed_case storage-container-wrong-network minio
EFFECTIVE_LIVE_NETWORKS='{"aaa_unrelated":{}}'
check 'контейнер Garage вне подтверждённой сети блокирует зеркалирование' 1 "$(run_e do_rollback)"
check 'копирование не запустилось в посторонней сети' 0 "$([ ! -e copies ]; echo $?)"
unset EFFECTIVE_LIVE_NETWORKS

installed_case nonpublic-history
touch history-shadowed
check 'сверка отказывает, если EF видит другой журнал' 1 "$(run_e do_rollback)"
check 'отказ произошёл без запуска прежнего API' 0 "$(unchanged_target)"
check 'SQL проверяет совпадение имён в той же транзакции' 0 "$(
    awk '/^BEGIN ISOLATION LEVEL/{begin=NR} /IS DISTINCT FROM/{guard=NR} /\\gexec/{read=NR}
         END {exit !(begin && begin < guard && guard < read)}' snapshot.sql; echo $?)"

echo
echo '── первая миграция MinIO → Garage ──'
begin_case first-garage minio
printf '# конфигурация из целевого выпуска\n' > "$NEW_DIR/garage.toml"
compose_overrides
EFFECTIVE_S3_BUCKET=from-override
EFFECTIVE_RELEASE_PATCHES='{"3.6.11":{"services":{"api":{"extra_hosts":["MinIO=192.0.2.10"]}}}}'
check 'прямой перенос при перенаправленном MinIO запрещён' 1 "$(run_e migrate_blobs target.env \
    "$(compose_model)" "$(compose_model -f "$NEW_DIR/docker-compose.yml" --env-file target.env)")"
check 'отказ до остановки приложения и запуска Garage' 0 "$([ ! -e stopped ] && [ ! -e garage-started ]; echo $?)"
unset EFFECTIVE_RELEASE_PATCHES
for version in 3.6.11 3.6.12; do
    EFFECTIVE_RELEASE_PATCHES="$(jq -cn --arg version "$version" \
        '{($version):{services:{api:{environment:{BLOBSTORAGE__BUCKET:"alternate"}}}}}')"
    check "прямой перенос при неоднозначном бакете выпуска $version запрещён" 1 "$(run_e migrate_blobs target.env \
        "$(compose_model)" "$(compose_model -f "$NEW_DIR/docker-compose.yml" --env-file target.env)")"
    check 'при неоднозначном бакете отказ до остановки и копирования' 0 "$(
        [ ! -e stopped ] && [ ! -e garage-started ] && [ ! -e copies ]; echo $?)"
done
unset EFFECTIVE_RELEASE_PATCHES
for startup in '{"command":["--BlobStorage:Bucket=alternate"]}' '{"entrypoint":["wrapper"]}'; do
    EFFECTIVE_RELEASE_PATCHES="$(jq -cn --argjson startup "$startup" '{"3.6.12":{services:{api:$startup}}}')"
    check "переопределение запуска целевого API блокирует прямой перенос: $startup" 1 "$(
        run_e migrate_blobs target.env "$(compose_model)" "$(compose_model -f "$NEW_DIR/docker-compose.yml" --env-file target.env)")"
    check 'текущий API работает, Garage не инициализирован, зеркало не запущено' 0 "$(
        [ ! -e stopped ] && [ ! -e garage-started ] && [ ! -e copies ]; echo $?)"
done
unset EFFECTIVE_RELEASE_PATCHES
check 'том монтирует готовый файл до запуска garage-init' 0 "$(run_e migrate_blobs target.env \
    "$(compose_model)" "$(compose_model -f "$NEW_DIR/docker-compose.yml" --env-file target.env)")"
check 'запущена инициализация с действительным файлом' 0 "$([ -f garage-started ]; echo $?)"
check 'копирование использует бакеты из эффективных конфигураций API' 'from-override-minio → from-override-garage' "$(cat used-buckets)"
check 'конфигурация Garage уже на месте' 0 "$(cmp -s "$NEW_DIR/garage.toml" garage.toml; echo $?)"
unset EFFECTIVE_S3_BUCKET
cd "$SB" || exit 1

echo
echo '── проверка защищённого update.sh целевого выпуска ──'
begin_case self-update
SELF="$SRC"
FORCE=1
for asset in missing empty mismatched changed matching; do
    curl() {
        case "$asset" in
            missing) return 22 ;;
            empty) : > "${*: -1}" ;;
            mismatched) printf '# no format marker\n' > "${*: -1}" ;;
            changed) { cat "$SRC"; printf '# changed\n'; } > "${*: -1}" ;;
            matching) cp "$SRC" "${*: -1}" ;;
        esac
    }
    expected=1; [ "$asset" != matching ] || expected=0
    check "проверка целевого скрипта с --force: $asset" "$expected" "$(run_e check_self_update)"
done
initial_failures=$bad

(
    check_project_visible() { :; }
    check_postgres_major() { :; }
    check_self_update() { :; }
    check_jobs() { :; }
    fetch_release_files() { cp "$NEW_DIR/docker-compose.yml" "$PRISTINE"; : > "$NEW_DIR/env.example"; }
    check_storage_migration() { :; }
    check_compose_drift() { :; }
    check_new_vars() { :; }
    legacy_notes() { :; }
    backup_db() { :; }
    pull_images() { :; }
    verify_mobile() { :; }
    curl() { :; }
    begin_case forward-without-history
    touch psql-fails
    NO_BACKUP=1
    check 'обновление реально переключает конфигурацию после ошибки снимка' 0 "$(run_e do_update)"
    check 'оператор получил предупреждение' да "$(said 'Штатный --rollback для этой попытки недоступен')"
    check 'новый выпуск переключён и запущен' 0 "$([ "$(env_get APP_VERSION)" = 3.6.12 ] && [ -f api-started ]; echo $?)"
    check 'автоматического отката этой попытки нет' 1 "$(run_e do_rollback)"
    [ "$bad" -eq "$initial_failures" ] || exit 1
)
check 'регрессия пути do_update при неизвестном состоянии журналов' 0 "$?"

if command -v flock >/dev/null; then
    begin_case concurrent-installation
    for args in '3.6.12' '--rollback' '--abort-rollback 3.6.11'; do
        (
            exec 8>> .update.lock
            flock -n 8
            # shellcheck disable=SC2086 # параметры здесь намеренно заданы несколькими словами
            bash "$SRC" $args > lock.out 2>&1
        )
        check "общая блокировка: $args" 1 "$?"
        check 'отказ называет блокировку установки' 0 "$(grep -q 'уже выполняется обновление или откат' lock.out; echo $?)"
    done
fi

begin_case bootstrap
VER=3.6.12
printf '#!/usr/bin/env bash\nprintf "old" > ran\n' > update.sh
cp update.sh previous-script
bootstrap="$(sed -n '/^    tmp=$(mktemp \.\/update.sh\.XXXXXX)/,/^)/p' "$(dirname "$SRC")/../docs/DEPLOYMENT.md" | sed '$d')"
for asset in missing empty mismatched matching; do
    curl() {
        case "$asset" in
            missing) return 22 ;;
            empty) : > "${*: -1}" ;;
            mismatched) printf '# no marker\n' > "${*: -1}" ;;
            matching) printf '#!/usr/bin/env bash\nMIGRATION_SNAPSHOT_FORMAT=2\nprintf "new" > ran\n' > "${*: -1}" ;;
        esac
    }
    if [ "$asset" = matching ]; then
        check 'инструкция устанавливает и запускает защищённый скрипт' 0 "$(run_e eval "$bootstrap")"
        check 'запустился установленный скрипт' new "$(cat ran)"
    else
        expected=1; [ "$asset" != missing ] || expected=22
        check "инструкция останавливается после ошибки загрузки: $asset" "$expected" "$(run_e eval "$bootstrap")"
        check 'установленный скрипт сохранён, обновление не запустилось' 0 "$(cmp -s update.sh previous-script && [ ! -e ran ]; echo $?)"
    fi
done
cd "$SB" || exit 1
