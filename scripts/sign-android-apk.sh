#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 || ( "$1" != test && "$1" != production ) ]]; then
    echo "Usage: $0 test|production UNSIGNED_APK OUTPUT_DIRECTORY" >&2
    exit 2
fi

mode=$1
unsigned_apk=$2
output=$3
tools="${ANDROID_HOME:?Set ANDROID_HOME}/build-tools/36.0.0"
umask 077
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT

if [[ $mode == test ]]; then
    alias=mob-release-test
    export APK_STORE_PASSWORD=bhs-android-test-only
    export APK_KEY_PASSWORD=$APK_STORE_PASSWORD
    keytool -genkeypair -storetype PKCS12 -keystore "$scratch/signing.p12" \
        -alias "$alias" -keyalg RSA -keysize 3072 -dname "CN=BHS.CRG Android release preview" \
        -validity 30 -storepass:env APK_STORE_PASSWORD
else
    : "${APK_KEYSTORE_BASE64:?Set APK_KEYSTORE_BASE64}" "${APK_KEY_ALIAS:?Set APK_KEY_ALIAS}"
    : "${APK_STORE_PASSWORD:?Set APK_STORE_PASSWORD}" "${APK_KEY_PASSWORD:?Set APK_KEY_PASSWORD}"
    : "${APK_CERT_SHA256:?Set APK_CERT_SHA256}"
    alias=$APK_KEY_ALIAS
    printf '%s' "$APK_KEYSTORE_BASE64" | base64 --decode > "$scratch/signing.p12"
    unset APK_KEYSTORE_BASE64
fi

apk=bhs-crg-field.apk
"$tools/zipalign" -P 16 -f 4 "$unsigned_apk" "$scratch/aligned.apk"
java -jar "$tools/lib/apksigner.jar" sign --ks "$scratch/signing.p12" --ks-key-alias "$alias" \
    --ks-pass env:APK_STORE_PASSWORD --key-pass env:APK_KEY_PASSWORD \
    --v4-signing-enabled false --out "$scratch/$apk" "$scratch/aligned.apk"

signature=$(java -jar "$tools/lib/apksigner.jar" verify --print-certs "$scratch/$apk")
fingerprint=$(sed -n 's/^Signer #1 certificate SHA-256 digest: //p' <<<"$signature")
if [[ ! $fingerprint =~ ^[[:xdigit:]]{64}$ ]]; then
    echo "APK signing certificate SHA-256 could not be read" >&2
    exit 1
fi
if [[ $mode == production && "${fingerprint,,}" != "${APK_CERT_SHA256,,}" ]]; then
    echo "APK signing certificate differs from APK_CERT_SHA256" >&2
    exit 1
fi
echo "APK signing certificate SHA-256: $fingerprint"

mkdir -p "$output"
cp "$scratch/$apk" "$output/$apk"
(cd "$output" && sha256sum "$apk" > "$apk.sha256")
chmod 0644 "$output/$apk" "$output/$apk.sha256"
