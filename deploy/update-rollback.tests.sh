
# Подключается update.tests.sh в изолированном каталоге с функциями продуктивного update.sh.
echo
echo '── снимки журнала EF, переключение и штатный откат ──'

history_fixture() {
    printf '%s\n' public\|present public\|migration\|20261123202931_DataSetRecognitionRevision \
        costs\|present plan\|absent work\|present work\|migration\|20261211000000_Work end
}

preflight_common() { CURRENT="$(env_get APP_VERSION)"; PGUSER=postgres; PGDB=bhs_crg; }
drop_left_converter() { :; }
wait_for_version() { [ ! -e wait-fails ]; }
network_of() { [ -n "$1" ] && echo fixture_network; }
compose() {
    local env=.env compose_file=docker-compose.yml override=0
    while [[ "$1" == -* ]]; do
        case "$1" in
            --env-file) env="$2" ;;
            -f)
                if [ "$2" = docker-compose.override.yml ]; then override=1; else compose_file="$2"; fi ;;
        esac
        shift 2
    done
    if [ "$compose_file" = docker-compose.yml ] && [ -f docker-compose.override.yml ]; then override=1; fi
    case "$1 ${2-}" in
        'logs --tail=50') : ;;
        'config --format')
            [ ! -e config-fails ] || return 1
            local version kind endpoint db password extra=''
            version="$(env_get APP_VERSION "$env")"
            [ ! -e wrong-images ] || version=9.9.9
            kind="$(storage_kind_of "$compose_file")"
            case "$kind" in minio) endpoint=minio:9000 ;; *) endpoint=garage:3900 ;; esac
            db="$(env_get POSTGRES_DB "$env")"; db="${db:-bhs_crg}"
            password="$(env_get POSTGRES_PASSWORD "$env")"; password="${password:-correct}"
            [ "$override" -eq 0 ] || extra="$(cat docker-compose.override.yml)"
            jq -cn --arg version "$version" --arg endpoint "$endpoint" --arg db "$db" --arg password "$password" --arg extra "$extra" \
                --arg pg "$(pg_major_of "$compose_file")" --arg actual "${EFFECTIVE_API_DB:-$db}" --arg secret "$(env_get GARAGE_SECRET "$env")" \
                '{name:"test-deploy",services:{
                    postgres:{image:("postgres:"+$pg+"-alpine"),environment:{POSTGRES_USER:"postgres", POSTGRES_DB:$db, POSTGRES_PASSWORD:$password}},
                    api:{image:("ghcr.io/pavru/bhs.crg-api:"+$version),extra:$extra,environment:{
                        ConnectionStrings__Postgres:("Host=postgres;Port=5432;Database="+$actual+";Username=postgres;Password="+$password),
                        BlobStorage__Endpoint:$endpoint, BlobStorage__AccessKey:"key",BlobStorage__SecretKey:($secret|if length>0 then . else "secret" end), BlobStorage__Bucket:"test-objects"}},
                    web:{image:("ghcr.io/pavru/bhs.crg-web:"+$version)}}}'
            ;;
        'config '*)
            [ ! -e config-fails ] || return 1
            local version
            version="$(env_get APP_VERSION "$env")"
            [ ! -e wrong-images ] || version=9.9.9
            printf 'name: test-deploy\nservices:\n  api:\n    image: ghcr.io/pavru/bhs.crg-api:%s\n' "$version"
            printf '  web:\n    image: ghcr.io/pavru/bhs.crg-web:%s\n' "$version"
            ;;
        'exec -T')
            local supplied sql
            IFS= read -r supplied
            sql="$(cat)"
            if [ "$supplied" != correct ]; then return 1; fi
            if [[ "$sql" == 'SELECT 1;' ]]; then
                [ ! -e unavailable-db ] && echo 1; return
            fi
            printf '%s\n' "$sql" > snapshot.sql
            cat current.history
            [ ! -e psql-fails ] ;;
        'stop -t')
            [ ! -e stop-fails ] || return 1
            if [ -e commit-on-stop ]; then cp commit-on-stop current.history; fi
            : > stopped ;;
        'rm -f')
            [ -e stopped ] || return 1
            rm -f target-container old-container ;;
        'ps -q') echo garage-container ;;
        'ps ') : ;;
        'up -d')
            if [[ "$*" == *'--no-deps minio' ]]; then return 0; fi
            printf '%s\n' "$override" > api-started
            if [ ! -e up-fails ]; then
                cp .env old-container
                rm -f target-container
            else
                return 1
            fi ;;
        *) echo "Unexpected compose $*" >&2; return 75 ;;
    esac
}
docker() {
    case "$1" in
        ps)
            if [[ "$*" == *--filter\ status=running* ]]; then
                if [ -e still-running ] || [ ! -e stopped ]; then echo live-api; fi
            else
                if [ -e old-container ]; then echo old-api; fi
                if [ -e target-container ]; then echo target-api; fi
            fi ;;
        inspect)
            case "$4" in
                old-api) echo "ghcr.io/pavru/bhs.crg-api:$(env_get APP_VERSION old-container)" ;;
                target-api) echo "ghcr.io/pavru/bhs.crg-api:$(env_get APP_VERSION target-container)" ;;
                *) return 1 ;;
            esac ;;
        image) return 0 ;;
        run)
            [ ! -e unavailable-storage ] && [[ "$*" != *S3_SECRET=wrong* ]] ;;
        *) return 99 ;;
    esac
}
mirror_blobs() {
    [ -e stopped ] && [ ! -e target-container ] || return 1
    printf '%s\n' "${9}" >> copies
    if [ -f garage-objects ]; then cp garage-objects minio-objects; fi
}

garage_inventory() {
    [ ! -e inventory-unreadable ] || return 1
    if [ -e garage-objects ]; then
        file_hash garage-objects
    else
        sha256sum </dev/null | cut -d' ' -f1
    fi
}

prepare_release() {
    mkdir -p "$NEW_DIR"
    local kind="$1"
    printf 'services:\n  postgres:\n    image: postgres:18-alpine\n  garage:\n    image: dxflrs/garage:v2\n' > "$NEW_DIR/docker-compose.yml"
    if [ "$kind" = minio ]; then
        printf 'services:\n  postgres:\n    image: postgres:18-alpine\n  minio:\n    image: ghcr.io/pavru/minio:v1\n  createbuckets:\n    image: ghcr.io/pavru/mc:v1\n' \
            > "$NEW_DIR/docker-compose.yml"
    fi
    printf 'APP_VERSION=%s\nMODULES_ENABLED=\nGARAGE_KEY_ID=GKfixture\nGARAGE_BUCKET=test-objects\n' "$TARGET" > target.env
}

new_transition() {
    compose_overrides
    # Эта функция запускает те же операции переключения, что и do_update.
    replace_config docker-compose.yml "docker-compose.yml.prev-$STAMP"
    replace_config .env ".env.prev-$STAMP"
    save_migrations_snapshot
    write_transition target.env
}

use_target_files() {
    cp "$NEW_DIR/docker-compose.yml" docker-compose.yml
    cp target.env .env
    cp target.env target-container
}

begin_case() {
    cd "$SB" || exit 1
    mkdir "$1" && cd "$1" || exit 1
    CURRENT=3.6.11; TARGET=3.6.12; STAMP=20261214-000000-1
    PGUSER=postgres; PGDB=bhs_crg
    printf 'APP_VERSION=%s\nMODULES_ENABLED=\nGARAGE_KEY_ID=GKfixture\nGARAGE_BUCKET=test-objects\n' "$CURRENT" > .env
    prepare_release "${2:-garage}"
    cp "$NEW_DIR/docker-compose.yml" docker-compose.yml
    printf '# исходная конфигурация\n' >> docker-compose.yml
    prepare_release garage
    history_fixture > current.history
}

installed_case() {
    begin_case "$@"
    new_transition
    use_target_files
    activate_transition "$STAMP"
}

unchanged_target() {
    cmp -s .env target.env && cmp -s docker-compose.yml "$NEW_DIR/docker-compose.yml" && [ ! -e api-started ]
    echo $?
}

begin_case snapshot
raw="$(migrations_snapshot read)"
check 'снимок содержит историю отключённого work' 0 "$(grep -q 'work|migration|' <<< "$raw"; echo $?)"
check 'пустой Costs отличается от отсутствующего Plan' "costs|present plan|absent" "$(awk -F'|' '$1 == "costs" {c=$0} $1 == "plan"{p=$0} END {print c,p}' <<< "$raw")"
for schema in public costs plan work; do
    check "SQL проверяет схему $schema" 0 "$(grep -q "'$schema'" snapshot.sql; echo $?)"
done
check 'SQL использует один согласованный снимок psql' 0 "$(grep -q 'REPEATABLE READ READ ONLY' snapshot.sql; echo $?)"
touch psql-fails
check 'частичный вывод ошибочного psql не передаётся' '' "$(migrations_snapshot read)"
check 'при сбое снимок не публикуется' 0 "$(run_e save_migrations_snapshot)"
check 'обновление предупреждает' да "$(said 'Штатный --rollback для этой попытки недоступен')"
check 'нет файла снимка' 0 "$([ ! -e "migrations.prev-$STAMP" ]; echo $?)"
rm psql-fails
sed -i '/^public/d' current.history
check 'отсутствие ядра делает снимок неполным' 1 "$(run_e migrations_snapshot read)"
check 'непрочитанный журнал ядра назван' да "$(said 'Журнал EF ядра (public)')"
sed -i '1i public|present' current.history
check 'пустой журнал ядра также не подтверждает совместимость' 1 "$(run_e migrations_snapshot read)"

for spec in \
    'work|20261212222337_NonProjectReports' 'costs|20261213000000_CostsOnly' 'plan|20261213000000_PlanOnly' \
    'public|20261125000000_WorkContentRollbackBarrier' 'public|20261130000000_PlanOfferAuditRollbackBarrier'; do
    schema="${spec%%|*}"; migration="${spec#*|}"
    installed_case "$migration"
    sed -i "s/^$schema|absent/$schema|present/" current.history
    awk -F'|' -v schema="$schema" -v migration="$migration" '
        /^end$/ && found { print schema "|migration|" migration; found=0 }
        $1 != schema && found { print schema "|migration|" migration; found=0 }
        { print }
        $1 == schema { found=1 }
    ' current.history > changed.history
    mv changed.history current.history
    check "отказ с новой миграцией $migration" 1 "$(run_e do_rollback)"
    check "отказ называет $schema/$migration" да "$(said "$schema|migration|$migration")"
    check 'после отказа исходные рабочие файлы на месте, прежний API не запущен' 0 "$(unchanged_target)"
done

installed_case appeared
sed -i 's/^plan|absent/plan|present/' current.history
check 'появился пустой журнал' 1 "$(run_e do_rollback)"
check 'отказ называет Plan' да "$(said 'plan|present')"
check 'прежний API не запущен' 0 "$(unchanged_target)"

installed_case success
check 'совпавшие журналы разрешают откат, в том числе при отсутствующем Plan' 0 "$(run_e do_rollback)"
check 'возвращается версия 3.6.11' 3.6.11 "$(env_get APP_VERSION)"
check 'в транзакцию входят только после ожидания обоих замков' 0 "$(awk '/383112026/{a=NR} /383122026/{b=NR} /^BEGIN/{exit !(a && a<b && b<NR)}' snapshot.sql; echo $?)"
check 'после успеха снимок уже нельзя использовать' 1 "$(run_e do_rollback)"

for case_name in psql-fails stop-fails still-running commit-on-stop; do
    installed_case "$case_name"
    touch "$case_name"
    if [ "$case_name" = commit-on-stop ]; then
        sed '/^end/i work|migration|20261212222337_NonProjectReports' current.history > commit-on-stop
    fi
    check "отказ финальной проверки: $case_name" 1 "$(run_e do_rollback)"
    check 'старые файлы не возвращались и прежний API не запускался' 0 "$(unchanged_target)"
done

installed_case postgres-major
sed -i 's/postgres:18/postgres:16/' "docker-compose.yml.prev-$STAMP"
# Подменяем валидную запись перехода, как если бы предыдущий выпуск действительно использовал 16.
old_contents="$(head -n 12 ".update-transition-$STAMP" | sed "5s/.*/$(file_hash "docker-compose.yml.prev-$STAMP")/")"
write_checksums ".update-transition-$STAMP" "$old_contents"
check 'переход между мажорами PG блокируется' 1 "$(run_e do_rollback)"
check 'диагностика называет мажор PostgreSQL' да "$(said 'Мажорная версия PostgreSQL')"
check 'отказ происходит до остановки API' 0 "$([ ! -e stopped ]; echo $?)"

for case_name in legacy format invalid wrong-release absent; do
    installed_case "$case_name"
    case "$case_name" in
        legacy) rm "$ACTIVE_TRANSITION"; printf '%s\n' 20261123202931_DataSetRecognitionRevision > "migrations.prev-$STAMP" ;;
        format) sed -i 's/^format|2/format|99/' "migrations.prev-$STAMP" ;;
        invalid) sed -i '/^costs/d' "migrations.prev-$STAMP" ;;
        wrong-release) sed -i 's/^to|.*/to|3.8.0/' "migrations.prev-$STAMP" ;;
        absent) mv "migrations.prev-$STAMP" migrations.prev-earlier ;;
    esac
    check "непригодный снимок: $case_name" 1 "$(run_e do_rollback)"
    case "$case_name" in
        legacy) reason='старого формата' ;;
        format) reason='неизвестный формат' ;;
        invalid) reason='повреждён или неполон' ;;
        wrong-release) reason='другой попытке или выпускам' ;;
        absent) reason='Нет полного снимка' ;;
    esac
    check "диагностика: $case_name" да "$(said "$reason")"
    check 'рабочие файлы сохраняются и API не запущен' 0 "$(unchanged_target)"
done

installed_case interrupted-forward
CURRENT=3.6.12; TARGET=3.6.13; STAMP=20261214-000000-2
prepare_release garage
new_transition
check 'попытка до замены файлов не вытесняет прежний переход' 0 "$(run_e do_rollback)"
check 'откатились именно на 3.6.11' 3.6.11 "$(env_get APP_VERSION)"

begin_case mixed-forward
new_transition
cp "$NEW_DIR/docker-compose.yml" docker-compose.yml
check 'неясный результат переключения блокирует откат' 1 "$(run_e do_rollback)"
check 'диагностика называет частичное переключение' да "$(said 'Рабочие файлы частично переключены')"
check 'частичное переключение не запускает API' 0 "$([ ! -e api-started ]; echo $?)"

installed_case activated-without-snapshot
CURRENT=3.6.12; TARGET=3.6.13; STAMP=20261214-000000-2
touch psql-fails
prepare_release garage
new_transition
use_target_files
rm psql-fails
check 'переключённая попытка без снимка блокирует выбор раннего снимка' 1 "$(run_e do_rollback)"
check 'поздняя попытка определилась' да "$(said "активной попытки $STAMP")"
check 'поздняя версия сохранилась' 3.6.13 "$(env_get APP_VERSION)"

for failure in between-files up-fails wait-fails; do
    installed_case "$failure"
    touch "$failure"
    if [ "$failure" = between-files ]; then
        mv() { [ ! -e between-files ] || [[ "${*: -1}" != .env ]] || return 1; command mv "$@"; }
    fi
    check "первая попытка прервалась: $failure" 1 "$(run_e do_rollback)"
    check 'запись отката сохранилась' 0 "$([ -f "$ROLLBACK_STATE" ]; echo $?)"
    if [ "$failure" = between-files ]; then
        check 'повтор начнётся с исходным Compose и целевым .env' 0 "$(
            cmp -s docker-compose.yml "docker-compose.yml.prev-$STAMP" && cmp -s .env target.env; echo $?)"
    fi
    rm -f "$failure"
    check 'повтор откатил ту же попытку' 0 "$(run_e do_rollback)"
    unset -f mv 2>/dev/null || true
done

for failure in migration file record; do
    installed_case "retry-$failure"
    touch wait-fails
    check 'первый откат не подтвердился' 1 "$(run_e do_rollback)"
    rm -f wait-fails api-started
    case "$failure" in
        migration) sed -i '/^end/i work|migration|20261212222337_NonProjectReports' current.history ;;
        file) echo '# edit' >> .env ;;
        record) printf 'damaged\n' > "$ROLLBACK_STATE" ;;
    esac
    check "повтор отказывает при $failure" 1 "$(run_e do_rollback)"
    check 'прежний API повторно не стартовал' 0 "$([ ! -e api-started ]; echo $?)"
done

echo
echo '── откат между хранилищами Garage и MinIO ──'
installed_case storage-rollback minio
echo first > garage-objects
touch compose-write-fails
mv() { [ ! -e compose-write-fails ] || [[ "${*: -1}" != docker-compose.yml ]] || return 1; command mv "$@"; }
check 'откат прерывается после сверки и до первой замены' 1 "$(run_e do_rollback)"
check 'ни один выпуск не запускается после сбоя замены' 0 "$(unchanged_target)"
check 'отметка сверки сохранена' 0 "$(grep -Fxq mirrored "$ROLLBACK_STATE"; echo $?)"
rm compose-write-fails
check 'повтор с действительной отметкой завершает откат' 0 "$(run_e do_rollback)"
check 'копирование выполнено один раз' 1 "$(wc -l < copies | tr -d ' ')"

installed_case storage-recopy minio
echo first > garage-objects
touch compose-write-fails
check 'первый откат прерывается после сверки' 1 "$(run_e do_rollback)"
rm compose-write-fails
cp target.env target-container
printf '%s\n' first second > garage-objects
check 'пуск целевого API инвалидировал отметку' 0 "$(run_e do_rollback)"
check 'при повторе доставлены новые объекты' 0 "$(cmp -s garage-objects minio-objects; echo $?)"
check 'выполнены два переноса' 2 "$(wc -l < copies | tr -d ' ')"
installed_case storage-recopy-removed minio
echo first > garage-objects
touch compose-write-fails
check 'перенос сохранён перед сбоем' 1 "$(run_e do_rollback)"
rm compose-write-fails
printf '%s\n' first after-restart > garage-objects
rm -f target-container
check 'повтор распознаёт новые объекты и без контейнера API' 0 "$(run_e do_rollback)"
check 'в MinIO появились новые объекты' 0 "$(cmp -s garage-objects minio-objects; echo $?)"
unset -f mv

installed_case storage-diverged minio
touch wait-fails
check 'возможен запуск прежнего API' 1 "$(run_e do_rollback)"
cp target.env target-container
rm -f wait-fails api-started
check 'копирование поверх MinIO запрещено при потере отметки' 1 "$(run_e do_rollback)"
check 'в отказе указана ручная сверка' да "$(said 'Сверьте оба хранилища вручную')"
check 'прежний API не перезапустился' 0 "$([ ! -e api-started ]; echo $?)"
check 'перенос поверх MinIO не повторился' 1 "$(wc -l < copies | tr -d ' ')"

installed_case storage-diverged-removed minio
echo initial > garage-objects
touch wait-fails
check 'старый API уже мог запуститься' 1 "$(run_e do_rollback)"
printf '%s\n' initial after-restart > garage-objects
rm -f target-container wait-fails api-started
check 'исчезновение контейнера не разрешает затереть MinIO' 1 "$(run_e do_rollback)"
check 'прежний API снова не запустился' 0 "$([ ! -e api-started ]; echo $?)"

begin_case effective-db-mismatch
EFFECTIVE_API_DB=api_database
new_transition
use_target_files
activate_transition "$STAMP"
check 'не записывается снимок другой файловой базы' 0 "$([ ! -e "migrations.prev-$STAMP" ]; echo $?)"
check 'выпуск не откатывается по журналам чужой БД' 1 "$(run_e do_rollback)"
unset EFFECTIVE_API_DB

begin_case rollback-with-override
printf '%s\n' 'настройки локального прокси' > docker-compose.override.yml
new_transition
use_target_files
activate_transition "$STAMP"
check 'откат с действительным Compose override разрешён' 0 "$(run_e do_rollback)"
check 'при запуске прежнего API override на месте' 1 "$(cat api-started)"

echo
echo '── прекращение отката и новый эталон Compose ──'
for issue in migration damaged; do
    installed_case "abort-$issue"
    touch wait-fails
    check 'предыдущий запуск не подтвердился' 1 "$(run_e do_rollback)"
    rm -f wait-fails api-started
    if [ "$issue" = migration ]; then
        sed -i '/^end/i work|migration|20261212222337_NonProjectReports' current.history
    else
        printf 'damaged\n' > "$ROLLBACK_STATE"
    fi
    check 'повтор отката действительно отказал' 1 "$(run_e do_rollback)"
    TARGET=3.6.11
    cp .env expected-env
    cp docker-compose.yml expected-compose
    cp current.history expected-db
    printf '# чужой эталон\n' > "$RELEASE_REF"
    for failure in still-running wrong-images unavailable-db unavailable-storage; do
        touch "$failure"
        check "прекращение запрещено: $failure" 1 "$(run_e abort_rollback)"
        rm "$failure"
    done
    rm() { [[ "${*: -1}" != "$RELEASE_REF" ]] || [ ! -e fail-clean ]; [ "$?" -eq 0 ] && command rm "$@"; }
    touch fail-clean
    check 'сбой удаления эталона оставляет операцию открытой' 1 "$(run_e abort_rollback)"
    check 'запись операции сохранена' 0 "$([ -e "$ROLLBACK_STATE" ]; echo $?)"
    for env_line in 'POSTGRES_PASSWORD=wrong' 'GARAGE_SECRET=wrong'; do
        printf '%s\n' "$env_line" >> .env
        check "прекращение запрещено с неверным секретом: ${env_line%%=*}" 1 "$(run_e abort_rollback)"
        check 'запись сохранена при неуспешной аутентификации' 0 "$([ -f "$ROLLBACK_STATE" ]; echo $?)"
        cp expected-env .env
    done
    rm fail-clean
    mv() { [[ "${*: -1}" != .update-rollback.aborted.* ]] || [ ! -e fail-close ]; [ "$?" -eq 0 ] && command mv "$@"; }
    touch fail-close
    check 'сбой закрытия после удаления эталона' 1 "$(run_e abort_rollback)"
    check 'эталон удалён до попытки закрытия' 0 "$([ ! -e "$RELEASE_REF" ] && [ -e "$ROLLBACK_STATE" ]; echo $?)"
    check 'после инвалидации откат запрещён даже до завершения прекращения' 1 "$(run_e do_rollback)"
    rm fail-close
    check 'повтор закрывается без эталона' 0 "$(run_e abort_rollback)"
    check 'прекращение сохраняет рабочие файлы и базу и не запускает API' 0 "$(
        cmp -s expected-env .env && cmp -s expected-compose docker-compose.yml &&
            cmp -s expected-db current.history && [ ! -e api-started ]; echo $?)"
    check 'спорный переход погашен' 1 "$(run_e do_rollback)"
    CURRENT=3.6.11; TARGET=3.6.13; STAMP=20261214-000000-7
    prepare_release garage
    cp docker-compose.yml published-compose
    curl() { printf '%s\n' "$*" > fetched; cp published-compose "${*: -1}"; }
    cp "$NEW_DIR/docker-compose.yml" "$PRISTINE"
    check 'новый предполёт принимает неизменённый Compose без --compose-merged' 0 "$(run_e check_compose_drift)"
    check 'эталон запрошен по восстановленной версии' 0 "$(grep -q '/v3.6.11/docker-compose.yml' fetched; echo $?)"
    printf '\n# действительная локальная правка\n' >> docker-compose.yml
    check 'действительная правка по-прежнему останавливает предполёт' 1 "$(run_e check_compose_drift)"
    unset -f rm mv
    cp published-compose docker-compose.yml
    new_transition
    use_target_files
    activate_transition "$STAMP"
    check 'новый полный снимок разрешает откат' 0 "$(run_e do_rollback)"
done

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
