#!/usr/bin/env bash
set -euo pipefail

image=${1:?Pass the locally loaded web image}
release_files=${2:?Pass the directory containing the release APK}
apk=bhs-crg-field.apk
scratch=$(mktemp -d)
container=
cleanup() {
    local status=$?
    if [[ -n $container ]]; then
        if [[ $status != 0 ]]; then docker logs "$container" >&2 || true; fi
        docker rm -f "$container" >/dev/null
    fi
    rm -rf -- "$scratch"
}
trap cleanup EXIT

# nginx resolves the API host at startup. The mobile files are served without an API.
container=$(docker run -d --add-host api:127.0.0.1 -p 127.0.0.1::8080 "$image")
origin="http://$(docker port "$container" 8080/tcp)"
# Во время старта nginx Docker может уже принимать соединения и сбрасывать их.
curl --silent --show-error --fail --retry 8 --retry-all-errors --retry-delay 1 \
    --max-time 5 \
    "$origin/m/join" -o "$scratch/join.html"
grep -q '<div id="root">' "$scratch/join.html"
curl --silent --show-error --fail --head "$origin/m/$apk" |
    grep -qi '^Content-Type: application/vnd.android.package-archive'
curl --silent --show-error --fail "$origin/m/$apk" -o "$scratch/$apk"
curl --silent --show-error --fail "$origin/m/$apk.sha256" -o "$scratch/$apk.sha256"
cmp "$release_files/$apk" "$scratch/$apk"
cmp "$release_files/$apk.sha256" "$scratch/$apk.sha256"
(cd "$scratch" && sha256sum --check "$apk.sha256")
curl --silent --show-error --fail -D "$scratch/manifest.headers" \
    "$origin/m/android-release.json" -o "$scratch/android-release.json"
grep -qi '^Cache-Control: no-store' "$scratch/manifest.headers"
cmp "$release_files/android-release.json" "$scratch/android-release.json"
digest="$(cut -d' ' -f1 "$scratch/$apk.sha256")"
apk_path="/m/apk/$digest/$apk"
curl --silent --show-error --fail -D "$scratch/download.headers" "$origin$apk_path" -o "$scratch/hashed.apk"
grep -qi '^Cache-Control: .*immutable' "$scratch/download.headers"
grep -qi '^Content-Type: application/vnd.android.package-archive' "$scratch/download.headers"
cmp "$scratch/$apk" "$scratch/hashed.apk"
missing=$(printf '%064d' 0)
[[ $(curl --silent --show-error -w '%{http_code}' -o /dev/null "$origin/m/apk/$missing/$apk") == 404 ]]
java -jar "${ANDROID_HOME:?Set ANDROID_HOME}/build-tools/36.0.0/lib/apksigner.jar" verify "$scratch/hashed.apk"
