#!/usr/bin/env python3
"""Publish the identity of the verified APK from this release."""

import hashlib
import json
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

APK = "bhs-crg-field.apk"
APPLICATION_ID = "biz.bimhouse.crg.fieldapp"


def version_code(version):
    if not re.fullmatch(r"(?:0|[1-9][0-9]{0,3})(?:\.(?:0|[1-9][0-9]{0,2})){2}", version):
        raise ValueError(f"Invalid release version: {version}")
    major, minor, patch = map(int, version.split("."))
    code = major * 1_000_000 + minor * 1_000 + patch
    if not 1 <= code <= 2_100_000_000:
        raise ValueError(f"Invalid Android versionCode: {code}")
    return code


def release_metadata(directory, version, tools):
    apk = directory / APK
    badging = subprocess.check_output([tools / "aapt", "dump", "badging", apk], text=True)
    package = re.search(
        r"^package: name='([^']+)' versionCode='([0-9]+)' versionName='([^']+)'",
        badging, re.MULTILINE,
    )
    min_sdk = re.search(r"^sdkVersion:'([0-9]+)'$", badging, re.MULTILINE)
    expected_code = version_code(version)
    if not package or package.groups() != (APPLICATION_ID, str(expected_code), version):
        raise ValueError(f"APK package or version differs from {APPLICATION_ID} {version} ({expected_code})")
    if not min_sdk or int(min_sdk[1]) != 26:
        raise ValueError("APK minSdk differs from the supported Android baseline (26)")

    signature = subprocess.check_output(
        ["java", "-jar", tools / "lib" / "apksigner.jar", "verify", "--print-certs", apk],
        text=True,
    )
    signers = re.findall(r"^Signer #[0-9]+ certificate SHA-256 digest: ([0-9a-f]{64})$", signature, re.MULTILINE)
    if len(signers) != 1:
        raise ValueError("Expected one verified APK certificate")

    with zipfile.ZipFile(apk) as archive:
        protocols = json.loads(archive.read("assets/field-protocols.json"))
    if protocols != [1] or type(protocols[0]) is not int:
        raise ValueError("APK protocols differ from the implemented field routes [1]")

    with apk.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    checksum = (directory / f"{APK}.sha256").read_text().split()
    if checksum not in ([digest, APK], [digest, "*" + APK]):
        raise ValueError("APK bytes differ from the release checksum")
    apk_path = f"apk/{digest}/{APK}"
    hashed_apk = directory / apk_path
    hashed_apk.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(apk, hashed_apk)

    meta = dict(
        versionCode=expected_code, versionName=version, applicationId=APPLICATION_ID,
        minSdk=int(min_sdk[1]), protocolVersions=protocols, signerSha256=signers[0],
        sha256=digest, apkPath=f"/m/{apk_path}",
    )
    (directory / "android-release.json").write_text(json.dumps(meta, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    release_dir, product_version, build_tools = sys.argv[1:]
    release_metadata(Path(release_dir), product_version, Path(build_tools))
