#!/usr/bin/env python3
"""Verify the Actions runs that cover the exact state published by Release."""

import argparse
import json
import subprocess
import sys

from android_version import version_code
from ci_changes import PROPS, classify_diff, first_parent, git, version_from_props

WORKFLOW = ".github/workflows/ci.yml"
FULL_JOBS = {
    "Backend (сборка + тесты)",
    "Frontend (типы + тесты + линт)",
    "Скрипт обновления (логика)",
    *(f"Живые прогоны (браузер) ({shard}/3)" for shard in range(1, 4)),
}
VERSION_JOBS = {"Backend — сборка Debug", "Метаданные версии Android"}


def release_history(sha):
    """Return the last code SHA and the most recent version-only SHA, if any."""
    bump = None
    commit = sha
    while parent := first_parent(commit):
        mode, _ = classify_diff(parent, commit)
        if mode == "full":
            break
        if mode == "version" and bump is None:
            bump = commit
        commit = parent
    return commit, bump


def github_api(endpoint):
    return json.loads(subprocess.check_output(["gh", "api", endpoint]))


def latest_push_ci(api, sha):
    runs = api(f"workflows/ci.yml/runs?head_sha={sha}&branch=master&event=push&per_page=1")["workflow_runs"]
    if not runs:
        raise ValueError(f"Для {sha} отсутствует CI от push в master")
    run = runs[0]
    identity = (run["head_sha"], run["head_branch"], run["event"], run["path"])
    if identity != (sha, "master", "push", WORKFLOW):
        raise ValueError(f"Ответ CI не соответствует push {sha} в master: {identity}")
    if run["status"] != "completed":
        raise ValueError(f"CI на {sha} ещё не завершён ({run['status']}). Дождитесь окончания и повторите выпуск")
    if run["conclusion"] != "success":
        raise ValueError(f"CI на {sha} завершился как {run['conclusion']}. Проверьте прогон и повторите CI")
    return run


def require_jobs(api, sha, run, required):
    remaining = set(required)
    run_id = run["id"]
    # Re-run failed jobs сохраняет результаты работ, которые не перезапускались.
    # Читаем попытки от новой к старой: старый успех не заменяет свежий результат.
    for attempt in range(run["run_attempt"], 0, -1):
        response = api(f"runs/{run_id}/attempts/{attempt}/jobs?per_page=100")
        jobs = response["jobs"]
        if response["total_count"] != len(jobs):
            raise ValueError(f"Не получен полный список работ CI на {sha}, попытка {attempt}")
        seen = set()
        for job in jobs:
            name = job["name"]
            if name not in remaining and name not in seen:
                continue
            if name in seen or job["run_id"] != run_id or job["head_sha"] != sha:
                raise ValueError(f"Неоднозначный результат работы «{name}» на {sha}")
            if (job["status"], job["conclusion"]) != ("completed", "success"):
                raise ValueError(f"CI на {sha}: «{name}» — {job['status']}/{job['conclusion']}")
            remaining.remove(name)
            seen.add(name)
        if not remaining:
            return
    raise ValueError(f"CI на {sha}: нет результатов работ {', '.join(sorted(remaining))}")


def verify_release_ci(api, sha):
    version, _ = version_from_props(git("show", f"{sha}:{PROPS.decode()}"))
    version_code(version)
    code, bump = release_history(sha)
    required = {sha: set()}
    required.setdefault(code, set()).update(FULL_JOBS)
    if bump is not None:
        required.setdefault(bump, set()).update(VERSION_JOBS)

    runs = {commit: latest_push_ci(api, commit) for commit in required}
    for commit, jobs in required.items():
        run = runs[commit]
        print(f"CI на {commit}: прогон {run['id']}, попытка {run['run_attempt']}, success")
        if jobs:
            require_jobs(api, commit, run, jobs)
    for commit, run in runs.items():
        current = latest_push_ci(api, commit)
        if (run["id"], run["run_attempt"]) != (current["id"], current["run_attempt"]):
            raise ValueError(f"CI на {commit} сменился во время проверки. Повторите выпуск")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository")
    parser.add_argument("sha")
    args = parser.parse_args()
    if git("rev-parse", "--is-shallow-repository").strip() != b"false":
        raise ValueError("Для Release нужна полная история Git")
    if args.sha != git("rev-parse", "HEAD").decode("ascii").strip():
        raise ValueError("Checkout не соответствует выпускаемому SHA")

    def api(endpoint):
        return github_api(f"repos/{args.repository}/actions/{endpoint}")

    verify_release_ci(api, args.sha)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(f"::error::Release CI: {error}")
