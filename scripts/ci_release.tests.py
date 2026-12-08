#!/usr/bin/env python3
"""Exercise the CI classifier with Git trees and the Release gate with Actions API fixtures."""

from contextlib import chdir
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from urllib.parse import parse_qs, urlsplit

from android_version import version_code
from ci_changes import PROPS, classify_event, git
from release_ci import FULL_JOBS, VERSION_JOBS, WORKFLOW, release_history, verify_release_ci

PROPS_PATH = PROPS.decode()
VERSION_CASES = Path(__file__).resolve().parents[1] / "docs/field/android-version-codes.json"


def props(version, extra="", eol="\n"):
    text = f"<Project>\n  <PropertyGroup>\n    <Version>{version}</Version>\n  </PropertyGroup>\n{extra}</Project>\n"
    return text.replace("\n", eol).encode()


class Actions:
    def __init__(self):
        self.runs = {}
        self.jobs = {}
        self.requests = []

    def add_run(self, sha, names=(), *, status="completed", conclusion="success", attempt=1, **fields):
        run_id = len(self.runs) + 1
        self.runs[sha] = dict(
            id=run_id, head_sha=sha, head_branch="master", event="push", path=WORKFLOW,
            status=status, conclusion=conclusion, run_attempt=attempt,
        ) | fields
        if names:
            self.add_jobs(sha, attempt, names)

    def add_jobs(self, sha, attempt, names, conclusion="success"):
        run_id = self.runs[sha]["id"]
        jobs = self.jobs.setdefault((run_id, attempt), [])
        jobs.extend(dict(
            name=name, head_sha=sha, run_id=run_id, status="completed", conclusion=conclusion,
        ) for name in names)

    def __call__(self, endpoint):
        self.requests.append(endpoint)
        url = urlsplit(endpoint)
        args = parse_qs(url.query)
        if url.path == "workflows/ci.yml/runs":
            sha, = args.pop("head_sha")
            assert args == {"branch": ["master"], "event": ["push"], "per_page": ["1"]}
            return {"workflow_runs": [dict(self.runs[sha])] if sha in self.runs else []}

        runs, run_id, attempts, attempt, jobs = url.path.split("/")
        assert (runs, attempts, jobs) == ("runs", "attempts", "jobs")
        assert args == {"per_page": ["100"]}
        entries = self.jobs.get((int(run_id), int(attempt)), [])
        return dict(total_count=len(entries), jobs=entries)

    def queried_shas(self):
        return {parse_qs(urlsplit(path).query)["head_sha"][0]
                for path in self.requests if path.startswith("workflows/")}


class GitFixture(unittest.TestCase):
    def setUp(self):
        temp = self.enterContext(TemporaryDirectory())
        self.enterContext(chdir(temp))
        git("init", "--quiet", "-b", "master")
        git("config", "user.email", "ci@example.invalid")
        git("config", "user.name", "CI fixture")
        git("config", "core.autocrlf", "false")
        git("config", "commit.gpgsign", "false")
        self.base = self.commit(writes={PROPS_PATH: props("3.4.1"), "src/code": b"initial"})

    def commit(self, title="fixture", *, writes=None):
        for file, value in (writes or {}).items():
            path = Path(file)
            if value is None:
                path.unlink()
                continue
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(value)
        git("add", "-A")
        git("commit", "--quiet", "--allow-empty", "-m", title)
        return git("rev-parse", "HEAD").decode().strip()

    def bump(self, version="3.4.2"):
        return self.commit(writes={PROPS_PATH: props(version)})

    def plan(self, path="openspec/change.md"):
        return self.commit(writes={path: b"plan"})


class ClassificationTests(GitFixture):
    def test_numeric_only_under_ordinary_title_and_major_on_pr(self):
        patch = self.bump()
        self.assertEqual(classify_event("push", self.base, patch), ("version", "3.4.2"))
        major = self.bump("4.0.0")
        self.assertEqual(classify_event("pull_request", patch, major), ("full", "4.0.0"))
        self.assertEqual(classify_event("push", patch, major), ("version", "4.0.0"))

    def test_misleading_title_and_extra_target_import_or_file(self):
        modified = self.commit("chore: bump version [skip bump]", writes={
            PROPS_PATH: props("3.4.2", '  <Target Name="Extra" />\n  <Import Project="extra.props" />\n'),
        })
        self.assertEqual(classify_event("push", self.base, modified), ("full", "3.4.2"))
        mixed = self.commit("chore: bump version [skip bump]", writes={
            PROPS_PATH: props("3.4.3", '  <Target Name="Extra" />\n  <Import Project="extra.props" />\n'),
            "openspec/change.md": b"another file",
        })
        self.assertEqual(classify_event("push", modified, mixed), ("full", "3.4.3"))

    def test_whitespace_eol_and_file_mode_are_not_version(self):
        crlf = self.commit(writes={PROPS_PATH: props("3.4.2", eol="\r\n")})
        self.assertEqual(classify_event("push", self.base, crlf), ("full", "3.4.2"))
        changed = self.commit(writes={PROPS_PATH: props("3.4.3", eol="\r\n")})
        self.assertEqual(classify_event("push", crlf, changed), ("version", "3.4.3"))
        self.commit(writes={PROPS_PATH: props("3.4.4", eol="\r\n")})
        git("update-index", "--chmod=+x", PROPS_PATH)
        git("commit", "--quiet", "--amend", "--no-edit")
        chmod = git("rev-parse", "HEAD").decode().strip()
        self.assertEqual(classify_event("push", changed, chmod), ("full", "3.4.4"))

    def test_bad_version_and_non_increasing_version_are_rejected(self):
        before = self.base
        for invalid in ("03.4.2", "3.4.0", "3.4.1000", "2100.0.1", "3.4.2-preview"):
            with self.subTest(invalid=invalid):
                with self.assertRaises(ValueError):
                    classify_event("push", before, self.bump(invalid))
        duplicated = self.commit(writes={PROPS_PATH: props("3.4.2", "  <Version>3.4.2</Version>\n")})
        with self.assertRaises(ValueError):
            classify_event("push", before, duplicated)

    def test_repair_after_android_patch_overflow_requires_full_ci_and_increase(self):
        overflow = self.bump("3.4.1000")
        with self.assertRaisesRegex(ValueError, "должна расти"):
            classify_event("pull_request", overflow, self.bump("3.4.999"))
        git("checkout", "--quiet", "--detach", overflow)
        repaired = self.bump("3.5.0")
        self.assertEqual(classify_event("push", overflow, repaired), ("full", "3.5.0"))

    def test_android_code_matches_gradle_and_server_cases(self):
        for version, code in json.loads(VERSION_CASES.read_bytes()).items():
            with self.subTest(version=version):
                if code is None:
                    with self.assertRaises(ValueError):
                        version_code(version)
                else:
                    self.assertEqual(version_code(version), code)

    def test_whole_push_keeps_full_ci_for_code_and_version(self):
        self.commit(writes={"src/code": b"changed"})
        self.assertEqual(classify_event("push", self.base, self.bump()), ("full", "3.4.2"))

    def test_whole_push_rejects_last_version_downgrade(self):
        self.bump("3.4.3")
        head = self.bump("3.4.2")
        api = Actions()
        with self.assertRaisesRegex(ValueError, "3.4.3 → 3.4.2"):
            classify_event("push", self.base, head)
        with self.assertRaisesRegex(ValueError, "3.4.3 → 3.4.2"):
            verify_release_ci(api, head)
        self.assertEqual(api.requests, [])

    def test_whole_push_checks_earlier_version_transitions(self):
        self.commit(writes={"src/code": b"changed"})
        self.bump("3.4.3")
        self.bump("3.4.2")
        head = self.bump("3.4.4")
        with self.assertRaisesRegex(ValueError, "3.4.3 → 3.4.2"):
            classify_event("push", self.base, head)

    def test_whole_push_rejects_intermediate_android_overflow(self):
        self.bump("3.4.1000")
        head = self.bump("3.5.0")
        with self.assertRaisesRegex(ValueError, "3.4.1000"):
            classify_event("push", self.base, head)

    def test_whole_push_with_valid_bumps_stays_full_and_can_release(self):
        self.bump("3.4.2")
        head = self.bump("3.4.3")
        self.assertEqual(classify_event("push", self.base, head), ("full", "3.4.3"))
        api = Actions()
        api.add_run(self.base, FULL_JOBS)
        api.add_run(head, FULL_JOBS | VERSION_JOBS)
        verify_release_ci(api, head)
        self.assertEqual(api.queried_shas(), {self.base, head})

    def test_whole_push_keeps_full_ci_even_if_earlier_code_was_reverted(self):
        self.commit(writes={"src/code": b"changed"})
        reverted = self.commit(writes={"src/code": b"initial"})
        self.assertEqual(classify_event("push", self.base, self.plan()), ("full", None))
        self.assertEqual(classify_event("push", self.base, self.bump()), ("full", "3.4.2"))
        self.assertEqual(classify_event("pull_request", reverted, "HEAD^"), ("planning", None))

    def test_planning_chain_and_workflow_pr(self):
        self.plan()
        tip = self.plan("docs/tz/план.md")
        self.assertEqual(classify_event("push", self.base, tip), ("planning", None))
        head = self.commit(writes={".github/workflows/ci.yml": b"changed"})
        self.assertEqual(classify_event("pull_request", tip, head), ("full", None))

    def test_unknown_diff_errors(self):
        with self.assertRaises(subprocess.CalledProcessError):
            classify_event("push", "missing", self.base)


class ReleaseTests(GitFixture):
    def setUp(self):
        super().setUp()
        self.code = self.commit(writes={"src/code": b"code to release"})
        self.plan()
        self.bump()
        self.plan("docs/tz/plan.md")
        self.version = self.bump("3.5.0")
        self.tip = self.plan("openspec/later.md")

    def actions(self):
        api = Actions()
        api.add_run(self.tip)
        api.add_run(self.code, FULL_JOBS)
        api.add_run(self.version, VERSION_JOBS)
        return api

    def test_exact_code_and_latest_version_through_planning_chain(self):
        self.assertEqual(release_history(self.tip), (self.code, self.version))
        api = self.actions()
        verify_release_ci(api, self.tip)
        self.assertEqual(api.queried_shas(), {self.tip, self.code, self.version})
        verify_release_ci(api, self.version)

    def test_planning_only_tip_uses_full_code_run(self):
        api = Actions()
        git("checkout", "--quiet", "--detach", self.code)
        tip = self.plan("docs/tz/only.md")
        api.add_run(tip)
        api.add_run(self.code, FULL_JOBS)
        verify_release_ci(api, tip)
        self.assertEqual(api.queried_shas(), {tip, self.code})

    def test_rejects_missing_failed_cancelled_or_in_progress_runs(self):
        for bad_sha in (self.tip, self.code, self.version):
            for status, conclusion in (("completed", "failure"), ("completed", "cancelled"),
                                       ("in_progress", None), ("queued", None), (None, None)):
                with self.subTest(sha=bad_sha, status=status, conclusion=conclusion):
                    api = self.actions()
                    if status is None:
                        del api.runs[bad_sha]
                    else:
                        api.runs[bad_sha].update(status=status, conclusion=conclusion)
                    with self.assertRaisesRegex(ValueError, bad_sha):
                        verify_release_ci(api, self.tip)

    def test_green_light_run_cannot_substitute_for_full_run(self):
        api = self.actions()
        code_run = api.runs[self.code]["id"]
        api.jobs[(code_run, 1)] = []
        api.add_jobs(self.code, 1, VERSION_JOBS)
        api.add_jobs(self.code, 1, FULL_JOBS, "skipped")
        with self.assertRaisesRegex(ValueError, "skipped"):
            verify_release_ci(api, self.tip)

    def test_green_run_without_version_jobs_cannot_cover_bump(self):
        api = self.actions()
        del api.jobs[(api.runs[self.version]["id"], 1)]
        with self.assertRaisesRegex(ValueError, "Метаданные версии Android"):
            verify_release_ci(api, self.tip)

    def test_rejects_pr_other_branch_wrong_sha_and_other_workflow(self):
        for mismatch in ({"event": "pull_request"}, {"head_branch": "other"}, {"head_sha": self.base},
                         {"path": ".github/workflows/another.yml"}):
            with self.subTest(mismatch=mismatch):
                api = self.actions()
                api.runs[self.code].update(mismatch)
                with self.assertRaisesRegex(ValueError, "не соответствует"):
                    verify_release_ci(api, self.tip)

    def test_retry_uses_latest_result_of_each_job(self):
        api = self.actions()
        api.runs[self.code]["run_attempt"] = 2
        api.add_jobs(self.code, 2, {"Живые прогоны (браузер) (3/3)"})
        verify_release_ci(api, self.tip)
        api.jobs[(api.runs[self.code]["id"], 2)][0]["conclusion"] = "skipped"
        with self.assertRaisesRegex(ValueError, "skipped"):
            verify_release_ci(api, self.tip)

    def test_ci_changing_during_lookup_requires_retry(self):
        api = self.actions()

        def api_with_retry(endpoint):
            response = api(endpoint)
            if "/attempts/" in endpoint:
                api.runs[self.code]["run_attempt"] = 2
            return response

        with self.assertRaisesRegex(ValueError, "сменился"):
            verify_release_ci(api_with_retry, self.tip)

    def test_new_code_between_bumps_requires_its_own_run(self):
        new_code = self.commit(writes={"src/code": b"new change"})
        last_bump = self.bump("3.5.1")
        api = self.actions()
        api.add_run(last_bump, VERSION_JOBS)
        with self.assertRaisesRegex(ValueError, new_code):
            verify_release_ci(api, last_bump)
        api.add_run(new_code, FULL_JOBS)
        verify_release_ci(api, last_bump)

    def test_release_directly_from_code_requires_full_run(self):
        api = Actions()
        api.add_run(self.code, FULL_JOBS)
        verify_release_ci(api, self.code)

    def test_api_failure_is_a_release_failure(self):
        def failed_api(_):
            raise subprocess.CalledProcessError(1, ["gh", "api"])

        with self.assertRaises(subprocess.CalledProcessError):
            verify_release_ci(failed_api, self.tip)


if __name__ == "__main__":
    unittest.main()
