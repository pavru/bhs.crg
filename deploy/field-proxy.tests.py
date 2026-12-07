"""Приёмка двух префиксов с настоящим API. Запуск: python deploy/field-proxy.tests.py <порт API>.

Требуются Docker и тестовый экземпляр с включённым Work,
доступный из контейнера по host.docker.internal. Оба nginx используют конфигурации поставки.
"""

import argparse
import hashlib
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import UUID


DEPLOY = Path(__file__).resolve().parent


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True).strip()


APK = "bhs-crg-field.apk"
APK_TYPE = "application/vnd.android.package-archive"
APK_BYTES = b"fixture for the field APK proxy"


def verify(base, work_disabled, invitation, metadata):
    snapshot = json.loads((DEPLOY.parent / "docs/field/client-v1.json").read_text(encoding="utf-8"))
    for name in ("info", "ping"):
        case = snapshot["operations"][name]
        if work_disabled:
            try:
                with urlopen(base + case["request"]["path"], timeout=15):
                    raise ValueError(f"{name}: выключенный Work принял запрос")
            except HTTPError as error:
                if error.code != 501 or json.load(error).get("reason") != "module-disabled":
                    raise
            continue
        with urlopen(base + case["request"]["path"], timeout=15) as response:
            body = json.load(response)
            if response.status != case["status"]:
                raise ValueError(f"{name}: HTTP {response.status}")
            if response.headers.get("Cache-Control") != "no-store":
                raise ValueError(f"{name}: не подтверждён Cache-Control: no-store")
        if name == "info":
            if not body["organizationName"] or 1 not in body["protocolVersions"]:
                raise ValueError("Сведения не подтверждают организацию и протокол v1")
            if body.get("androidReleaseVersionCode") != metadata["versionCode"]:
                raise ValueError("Полевой прокси не передал ожидаемый код подставленного выпуском APK")
        elif body.get("ok") is not True:
            raise ValueError("Проверка связи не подтверждена")

    with urlopen(base + "/m/probe.txt", timeout=15) as response:
        if response.read() != b"field fixture":
            raise ValueError("Префикс /m/ не отдал файл поставки")

    with urlopen(base + "/m/android-release.json", timeout=15) as response:
        if response.headers.get("Cache-Control") != "no-store" or json.load(response) != metadata:
            raise ValueError("Прокси не передал актуальные метаданные APK")
    for path in (f"/m/{APK}", metadata["apkPath"]):
        with urlopen(Request(base + path, method="HEAD"), timeout=15) as response:
            if response.headers.get_content_type() != APK_TYPE:
                raise ValueError(f"{path}: неверный тип APK")
        with urlopen(base + path, timeout=15) as response:
            if hashlib.sha256(response.read()).hexdigest() != metadata["sha256"]:
                raise ValueError(f"{path}: изменились байты APK")
            if path == metadata["apkPath"] and "immutable" not in response.headers.get("Cache-Control", ""):
                raise ValueError(f"{path}: потеряна политика кеширования хеш-адреса")
    with urlopen(base + "/m/join", timeout=15) as response:
        if not response.read().startswith(b"<!doctype html>"):
            raise ValueError("Прокси потерял страницу приглашения")

    retired_apk = f"/m/apk/{'0' * 64}/{APK}"
    for path in ("/", "/api/version", "/api/work/assignments", "/api/field-suggestions", "/m/missing.apk", retired_apk):
        try:
            with urlopen(base + path, timeout=15) as response:
                raise ValueError(f"{path}: HTTP {response.status}, ожидался 404")
        except HTTPError as error:
            if error.code != 404:
                raise
            if path == retired_apk and error.headers.get("Cache-Control") != "no-store":
                raise ValueError(f"{path}: ответ об отсутствии APK не должен кешироваться")
    if invitation is not None:
        verify_session(base, snapshot["operations"], invitation)


def verify_session(base, operations, invitation):
    with urlopen(base + "/api/field/info", timeout=15) as response:
        instance_id = UUID(json.load(response)["instanceId"])
        if not instance_id.int:
            raise ValueError("Полевые сведения вернули пустой UUID")

    def post(name, body):
        case = operations[name]
        saved = case["request"]
        request = Request(base + saved["path"], json.dumps(body).encode(),
                          {"Content-Type": "application/json"}, method=saved["method"])
        try:
            with urlopen(request, timeout=15) as response:
                received = json.load(response)
                if response.status != case["status"] or not set(case["response"]) <= received.keys():
                    raise ValueError(f"{name}: ответ не соответствует договору v1")
        except HTTPError as error:
            raise ValueError(f"{name}: HTTP {error.code}") from error
        if received["employeeId"] != invitation["employeeId"]:
            raise ValueError(f"{name}: другой сотрудник")
        if UUID(received["instanceId"]) != instance_id:
            raise ValueError(f"{name}: другой экземпляр")
        if not received["accessToken"] or not received["refreshToken"]:
            raise ValueError(f"{name}: пустые учётные данные")
        return received

    joined = post("join", {"invitationCode": invitation["invitationCode"]})
    refreshed = post("refresh", {"refreshToken": joined["refreshToken"]})
    if refreshed["deviceId"] != joined["deviceId"] or refreshed["refreshToken"] == joined["refreshToken"]:
        raise ValueError("Refresh не обновил ту же сессию")
    if post("refresh", {"refreshToken": joined["refreshToken"]}) != refreshed:
        raise ValueError("Refresh не повторил результат ротации")
    request = Request(base + "/api/work/reports", headers={"Authorization": "Bearer " + refreshed["accessToken"]})
    try:
        with urlopen(request, timeout=15):
            raise ValueError("Внешний прокси пропустил полевую сессию в офисный API")
    except HTTPError as error:
        if error.code != 404:
            raise


def run(port, temp, work_disabled, invitation=None, hold=False):
    dockerfile = (DEPLOY / "Dockerfile.web").read_text(encoding="utf-8")
    image = re.search(r"^FROM (nginxinc/\S+)", dockerfile, re.M)[1]
    # Меняются только адреса стенда: пара конфигураций работает в одном сетевом пространстве.
    public = (DEPLOY / "field-proxy.conf.example").read_text(encoding="utf-8").replace("listen 80;", "listen 8081;")
    web = (DEPLOY / "nginx.conf").read_text(encoding="utf-8").replace("http://api:8080", f"http://host.docker.internal:{port}")
    (temp / "public.conf").write_text(public, encoding="utf-8")
    (temp / "web.conf").write_text(web, encoding="utf-8")
    (temp / "body-size.conf").write_text("client_max_body_size 600m;\n", encoding="utf-8")
    with urlopen(f"http://127.0.0.1:{port}/api/version", timeout=15) as response:
        version = json.load(response)["version"]
    major, minor, patch = map(int, version.split("."))
    digest = hashlib.sha256(APK_BYTES).hexdigest()
    metadata = dict(versionCode=major * 1000000 + minor * 1000 + patch, versionName=version,
                    applicationId="biz.bimhouse.crg.fieldapp", minSdk=26, protocolVersions=[1],
                    signerSha256="a" * 64, sha256=digest, apkPath=f"/m/apk/{digest}/{APK}")
    static = temp / "m"
    hashed = static / "apk" / digest
    hashed.mkdir(parents=True)
    (hashed / APK).write_bytes(APK_BYTES)
    (static / APK).write_bytes(APK_BYTES)
    (static / "probe.txt").write_bytes(b"field fixture")
    (static / "join.html").write_bytes(b'<!doctype html><div id="root"></div>')
    (static / "android-release.json").write_text(json.dumps(metadata), encoding="utf-8")
    args = []
    for name, path in (
        ("public.conf", "/etc/nginx/conf.d/public.conf"),
        ("web.conf", "/etc/nginx/conf.d/default.conf"),
        ("body-size.conf", "/tmp/nginx/body-size.conf"),
        ("m", "/usr/share/nginx/html/m"),
    ):
        args.extend(["--mount", f"type=bind,source={temp / name},target={path},readonly"])
    container = docker("run", "-d", "-p", "127.0.0.1::8081", "--add-host", "host.docker.internal:host-gateway",
                       *args, image)
    try:
        docker("exec", container, "nginx", "-t")
        address = docker("port", container, "8081/tcp")
        base = "http://" + address
        verify(base, work_disabled, invitation, metadata)
        if hold:
            print(base, flush=True)
            sys.stdin.read()
    finally:
        docker("rm", "-f", container)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("port", type=int, help="порт тестового API, доступный контейнеру")
    parser.add_argument("--work-disabled", action="store_true", help="проверить отказ на экземпляре без Work")
    parser.add_argument("--invitation-stdin", action="store_true",
                        help="прочитать JSON с invitationCode и employeeId для проверки подключения и refresh")
    parser.add_argument("--hold-stdin", action="store_true",
                        help="напечатать адрес прокси и держать его до закрытия stdin")
    options = parser.parse_args()
    invitation = json.load(sys.stdin) if options.invitation_stdin else None
    with tempfile.TemporaryDirectory() as directory:
        run(options.port, Path(directory), options.work_disabled, invitation, options.hold_stdin)
    print("Проверены сведения, связь, выдача файлов и границы внешнего прокси.")
    if invitation is not None:
        print("Через внешний прокси проверены подключение, refresh и повтор refresh.")
