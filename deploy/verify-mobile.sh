#!/bin/sh
set -eu

version=${1:?Expected release version}
origin=http://127.0.0.1:8080
apk=bhs-crg-field.apk
apk_type=application/vnd.android.package-archive
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT

fail() { printf '%s\n' "$*" >&2; exit 1; }
get() {
    curl --noproxy '*' -sS --max-time 120 --max-filesize "$3" \
        -H 'Cache-Control: no-cache' -o "$scratch/$2" -w '%{http_code} %{content_type}' "$origin$1"
}

result=$(get /api/version version.json 65536) || fail "API недоступен через web."
case $result in "200 application/json"*) ;; *) fail "Неверный ответ /api/version: $result."; esac
actual=$(jq -er '.version | strings' "$scratch/version.json") || fail "В /api/version нет версии API."
[ "$version" = "$actual" ] || fail "API сообщает $actual, ожидается $version."

result=$(get /m/android-release.json apk.json 65536) || fail "Метаданные APK недоступны."
case $result in "200 application/json"*) ;; *) fail "Неверный ответ /m/android-release.json: $result."; esac
meta="$scratch/apk.json"
jq -e --arg version "$version" '
    def digest: type == "string" and test("^[0-9a-f]{64}$");
    def release_code:
        split(".") | map(tonumber) | .[0] * 1000000 + .[1] * 1000 + .[2];
    (.versionName == $version)
    and ($version | test("^(0|[1-9][0-9]{0,3})(\\.(0|[1-9][0-9]{0,2})){2}$"))
    and (.versionCode == ($version | release_code) and .versionCode >= 1 and .versionCode <= 2100000000)
    and (.applicationId == "biz.bimhouse.crg.fieldapp")
    and (.minSdk == 26 and .protocolVersions == [1])
    and (.sha256 | digest) and (.signerSha256 | digest)
    and (.apkPath == ("/m/apk/" + .sha256 + "/bhs-crg-field.apk"))
' "$meta" >/dev/null || fail "Метаданные web не подтверждают APK выпуска $version."

result=$(get /api/field/info info.json 65536) || fail "Полевой API недоступен через web."
case $result in
    "200 application/json"*)
        jq -e --slurpfile apk "$meta" '
            .androidReleaseVersionCode == $apk[0].versionCode
            and (.minimumSenderVersionCode | type == "number" and . > 0 and floor == .)
            and .minimumSenderVersionCode <= $apk[0].versionCode
            and (.protocolVersions | index(1) != null)
        ' "$scratch/info.json" >/dev/null || fail "Полевой API и метаданные APK сообщают несовместимые выпуски."
        ;;
    "501 application/json"*)
        jq -e '.reason == "module-disabled" and .module == "work"' "$scratch/info.json" >/dev/null ||
            fail "Полевой API не подтвердил, что Work выключен."
        printf '%s\n' "Work выключен. Проверяем статическую поставку APK выпуска $version."
        ;;
    *) fail "Неверный ответ /api/field/info: $result." ;;
esac

digest=$(jq -r '.sha256' "$meta")
for path in "$(jq -r '.apkPath' "$meta")" "/m/$apk"; do
    result=$(get "$path" "$apk" 314572800) || fail "Не удалось скачать $path."
    [ "$result" = "200 $apk_type" ] || fail "Неверный ответ по $path: $result."
    printf '%s  %s\n' "$digest" "$scratch/$apk" | sha256sum -cs ||
        fail "Контрольная сумма $path отличается от метаданных."
done
printf '%s\n' "API $version и APK web сверены. SHA-256 $digest."
