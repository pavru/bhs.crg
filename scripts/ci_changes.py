#!/usr/bin/env python3
"""Classify Git tree changes for CI and the release gate."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

from android_version import version_code

PROPS = b"src/server/Directory.Build.props"
VERSION_LINE = re.compile(rb"^[ \t]*<Version>([^<>\r\n]+)</Version>[ \t]*\r?$", re.MULTILINE)
PLANNING_SCRIPT = Path(__file__).with_name("planning-only.sh")


def git(*args):
    return subprocess.check_output(["git", *args])


def first_parent(sha):
    # Проверяем сам объект, в том числе у корневого коммита.
    _, *parents = git("show", "-s", "--format=%H %P", sha, "--").decode("ascii").split()
    return parents[0] if parents else None


def version_from_props(blob):
    matches = list(VERSION_LINE.finditer(blob))
    try:
        project = ET.fromstring(blob)
    except ET.ParseError as error:
        raise ValueError(f"Неверный XML в {PROPS.decode()}: {error}") from error
    elements = list(project.iter("Version"))
    if len(matches) != 1 or len(elements) != 1:
        raise ValueError(f"В {PROPS.decode()} нужна ровно одна строка <Version>MAJOR.MINOR.PATCH</Version>")
    value = matches[0].group(1).decode("ascii")
    if elements[0].text != value:
        raise ValueError("Строка <Version> не совпадает с версией в XML")
    return value, matches[0].span(1)


def planning_only(base, head):
    bash = shutil.which("bash")
    if bash is None:
        raise OSError("bash не найден в PATH")
    result = subprocess.run([bash, PLANNING_SCRIPT.as_posix(), base, head], check=False)
    if result.returncode not in (0, 1):
        result.check_returncode()
    return result.returncode == 0


def classify_diff(base, head):
    """Return CI mode and the new version if the product version changed."""
    diff = git("diff", "--raw", "-z", "--no-abbrev", "--no-renames", "--no-relative",
               "--ignore-submodules=none", base, head, "--").split(b"\0")[:-1]
    changes = {path: header.split() for header, path in zip(diff[::2], diff[1::2], strict=True)}
    if PROPS not in changes:
        return ("planning" if planning_only(base, head) else "full"), None

    old_mode, new_mode, old_blob, new_blob, _ = changes[PROPS]
    if new_mode not in (b"100644", b"100755"):
        raise ValueError(f"{PROPS.decode()} должен оставаться обычным файлом")
    after = git("cat-file", "blob", new_blob.decode("ascii"))
    version, (start, end) = version_from_props(after)
    code = version_code(version)

    if old_mode not in (b":100644", b":100755"):
        return "full", version
    before = git("cat-file", "blob", old_blob.decode("ascii"))
    previous, _ = version_from_props(before)
    if previous == version:
        return "full", None
    try:
        previous_code = version_code(previous)
    except ValueError:
        # После выхода счётчика за предел Android допустим переход вперёд с полным CI.
        if not re.fullmatch(r"[0-9]+(?:\.[0-9]+){2}", previous):
            raise
        if tuple(map(int, version.split("."))) <= tuple(map(int, previous.split("."))):
            raise ValueError(f"Версия должна расти: {previous} → {version}") from None
        return "full", version
    if code <= previous_code:
        raise ValueError(f"Версия должна расти: {previous} → {version}")

    # Сравниваем байты файла, включая пробелы, тип перевода строки и конец файла.
    if len(changes) == 1 and old_mode[1:] == new_mode:
        if before == after[:start] + previous.encode("ascii") + after[end:]:
            return "version", version
    return "full", version


def classify_event(event, base, head):
    mode, version = classify_diff(base, head)
    if event == "pull_request":
        return ("full" if mode == "version" else mode), version

    if base == first_parent(head):
        return mode, version

    # Итоговый diff может скрыть промежуточный откат версии или изменение кода.
    commits = git("rev-list", "--first-parent", "--reverse", f"{base}..{head}").decode("ascii").split()
    if not commits:
        return "full", version

    parent = first_parent(commits[0])
    only_planning = mode == "planning" and parent == base
    for commit in commits:
        if parent is not None:
            transition, _ = classify_diff(parent, commit)
            only_planning = only_planning and transition == "planning"
        parent = commit
    return ("planning" if only_planning else "full"), version


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("event", choices=("push", "pull_request"))
    parser.add_argument("base")
    parser.add_argument("head")
    args = parser.parse_args()
    base = git("rev-parse", "--verify", f"{args.base}^{{commit}}").decode("ascii").strip()
    head = git("rev-parse", "--verify", f"{args.head}^{{commit}}").decode("ascii").strip()
    mode, version = classify_event(args.event, base, head)
    print(f"mode={mode}")
    if version is not None:
        print(f"version={version}")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(f"Классификация CI: {error}")
