"""Собирает интерактивную дорожную карту из текущей копии OpenSpec."""

import json
import re
import subprocess
from pathlib import Path
from tempfile import NamedTemporaryFile, TemporaryDirectory
import sys


HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from milestones import attach_milestones
CHANGES = HERE.parent / "changes"
CHANGE = re.compile(r"(?:plan|work)-\d{2}-[a-z0-9-]+|core-attachment-owner")
MOBILE_CHANGE = re.compile(r"mob-\d{2}-[a-z0-9-]+")
UNF_CHANGE = re.compile(r"unf-\d{2}-[a-z0-9-]+")
ARCHIVE = re.compile(r"\d{4}-\d{2}-\d{2}-(.+)")
TASK = re.compile(r"^- \[([ xX])\] (\d+(?:\.\d+)*[a-zа-я]?)\.? (.+)$", re.IGNORECASE)
PR_STEP = re.compile(r"^### (PR (\d+[A-Z]\d*)\.\s+.+)$")
PR_VERTEX = re.compile(r"^\| `([^`]+#[^`]+)` \| (.*?) \|")


def change_dirs(pattern=CHANGE):
    """Активная папка перекрывает архив, из архивов берётся самый свежий."""
    changes = {}
    for path in sorted((CHANGES / "archive").iterdir()):
        match = ARCHIVE.fullmatch(path.name)
        if match and pattern.fullmatch(match[1]) and (path / "tasks.md").is_file():
            changes[match[1]] = (path, True)
    for path in CHANGES.iterdir():
        if pattern.fullmatch(path.name) and (path / "tasks.md").is_file():
            changes[path.name] = (path, False)
    return changes


def read_tasks(path, change_id):
    return parse_tasks(path.read_text(encoding="utf-8-sig"), change_id)


def parse_tasks(text, change_id):
    title = change_id
    sections = []
    items = []
    last = None
    vertex = None
    for raw in text.splitlines():
        line = raw.rstrip()
        if line.startswith("# "):
            title = re.sub(r"^tasks:\s*", "", line[2:].strip(), flags=re.IGNORECASE)
            last = None
        elif line.startswith("## "):
            items = []
            sections.append({"title": line[3:].strip(), "items": items})
            match = re.match(r"^## \d+\. PR (\d+)\.", line)
            vertex = match[1] if match else "accept-final" if line.endswith(". Верификация") else None
            last = None
        elif sections and (match := PR_STEP.fullmatch(line)):
            sections[-1].setdefault("prSteps", []).append(match[1])
            vertex = match[2]
            last = None
        elif match := re.fullmatch(r"### Приёмка вехи (\d+)", line):
            vertex = f"accept-{match[1]}"
            last = None
        elif sections and (match := PR_VERTEX.match(line)):
            sections[-1].setdefault("vertices", []).append(
                (match[1], re.findall(r"`([^`]+)`", match[2])))
            last = None
        elif match := TASK.fullmatch(line):
            if not sections:
                sections.append({"title": "Задачи", "items": items})
            last = {"n": match[2], "text": match[3].strip(), "done": match[1] != " "}
            if vertex:
                last["vertex"] = f"{change_id}#{vertex}"
            items.append(last)
        elif last is not None and line.startswith(" "):
            last["text"] += " " + line.strip()
        elif line:
            last = None
    return title, sections


def git(*args):
    return subprocess.run(["git", "-C", str(HERE.parents[1]), *args],
                          capture_output=True, encoding="utf-8", check=False)


def first_product_merge(span):
    commits = git("log", "--first-parent", "--encoding=UTF-8", "--format=%H %s", span)
    if commits.returncode:
        raise ValueError(f"Не удалось прочитать историю {span}")
    for line in commits.stdout.splitlines():
        commit, _, title = line.partition(" ")
        if "[skip bump]" in title:
            continue
        diff = git("diff", "--no-renames", "--no-relative", "--name-only", "-z", f"{commit}^", commit)
        if diff.returncode:
            raise ValueError(f"Не удалось проверить состав коммита {commit}")
        paths = diff.stdout.rstrip("\0").split("\0")
        if not all(path.startswith(("docs/tz/", "openspec/")) for path in paths):
            return commit
    return None


def version_wait(sha, confirmed_manual_patch=None):
    """Проверка after и before из unbumped-merges.sh на одном SHA origin/master."""
    unknown = "Не удалось подтвердить повышение версии. Проверьте историю origin/master."
    props = "src/server/Directory.Build.props"
    history = git("log", "-2", "--first-parent", "--encoding=UTF-8", "--format=%H %s", "-G^[[:space:]]*<Version>[0-9]",
                  sha, "--", props)
    boundaries = history.stdout.splitlines()
    if history.returncode or not boundaries:
        return unknown
    base, _, subject = boundaries[0].partition(" ")
    # На границе мелкого клона появление всего файла может выглядеть как правка версии.
    if git("rev-parse", "--verify", f"{base}^").returncode:
        return unknown
    if commit := first_product_merge(f"{base}..{sha}"):
        return f"Ожидается повышение версии после {commit[:9]}. Обновите origin/master после коммита бота."
    if "[skip bump]" in subject or base == confirmed_manual_patch:
        return None
    shallow = git("rev-parse", "--is-shallow-repository")
    if shallow.returncode:
        return unknown
    if len(boundaries) < 2:
        return unknown if shallow.stdout.strip() == "true" else None
    previous = boundaries[1].partition(" ")[0]
    if shallow.stdout.strip() == "true" and git("rev-parse", "--verify", f"{previous}^").returncode:
        return unknown
    minors = []
    for revision in (previous, base):
        content = git("show", f"{revision}:{props}")
        matches = re.findall(r"^\s*<Version>(\d+\.\d+)\.\d+</Version>\s*$", content.stdout, re.M)
        if content.returncode or len(matches) != 1:
            return unknown
        minors.append(matches[0])
    if minors[0] == minors[1] and first_product_merge(f"{previous}..{base}^"):
        return f"После ручного PATCH {base[:9]} требуется подтверждение обработки меток version:minor."
    return None


def task_paths(sha, changes):
    tree = git("ls-tree", "-r", "--name-only", sha, "--", "openspec/changes")
    if tree.returncode:
        raise ValueError(f"Не прочитано дерево origin/master {sha}")
    changes_dir = Path("openspec/changes")
    archive_dir = changes_dir / "archive"
    paths = {}
    for path in tree.stdout.splitlines():
        if not path.endswith("/tasks.md"):
            continue
        directory = Path(path).parent
        folder = directory.parent
        if folder not in (changes_dir, archive_dir):
            continue
        name = directory.name
        archived = folder == archive_dir
        if archived:
            match = ARCHIVE.fullmatch(name)
            if not match:
                continue
            name = match[1]
        if (name in changes or UNF_CHANGE.fullmatch(name)) and (name not in paths or not archived or paths[name][1]):
            paths[name] = (path, archived)

    return paths


def published_text(sha, path):
    source = git("show", f"{sha}:{path}")
    if source.returncode:
        raise ValueError(f"Не прочитан {path} на коммите {sha}")
    return source.stdout.lstrip("\ufeff")


def config_by_change(raw, changes):
    result = {}
    for key, value in raw.items():
        matches = [name for name in changes if name == key or name.startswith(key + '-')]
        if key in changes:
            result[key] = value
        elif len(matches) == 1:
            result[matches[0]] = value
    return result


def preview_text_merge(local, ancestor, published):
    """Возвращает итоговый текст или None, если Git обнаружил конфликт."""
    if local == ancestor:
        return published
    if published == ancestor or local == published:
        return local
    with TemporaryDirectory() as folder:
        paths = []
        for name, content in (("local", local), ("ancestor", ancestor), ("published", published)):
            path = Path(folder) / name
            path.write_text(content, encoding="utf-8", newline="\n")
            paths.append(str(path))
        result = git("merge-file", "--stdout", *paths)
    if 1 <= result.returncode <= 127:
        # При конфликте единой редакции ещё нет. Сопоставим зависимости по задачам.
        return None
    if result.returncode:
        raise OSError(result.stderr.strip())
    return result.stdout


def preview_config_merge(local, ancestor, published):
    if local in (ancestor, published):
        return None
    merged = preview_text_merge(local, ancestor, published)
    return merged_changes(merged) if merged is not None else None


def merged_changes(text):
    def unique_keys(pairs):
        values = dict(pairs)
        if len(values) != len(pairs):
            raise ValueError("Повторяющийся ключ JSON после слияния.")
        return values

    config = json.loads(text, object_pairs_hook=unique_keys)
    changes = config.get("changes") if isinstance(config, dict) else None
    if not isinstance(changes, dict) or not all(isinstance(value, dict) for value in changes.values()):
        raise ValueError("Ожидается объект changes с условиями дорожной карты.")
    return changes


def master_evidence(changes, confirmed_manual_patch=None, conditions=None, local_text=None, local_tasks=None):
    revision = git("rev-parse", "--verify", "refs/remotes/origin/master")
    if revision.returncode:
        return None, "Для проверки готовности нужна ссылка origin/master."
    sha = revision.stdout.strip()
    paths = task_paths(sha, changes)
    ancestor = git("merge-base", "HEAD", sha)
    base = ancestor.stdout.strip() if ancestor.returncode == 0 else None
    old_paths = task_paths(base, changes) if base and base != sha else {}
    evidence = {}
    task_merge_wait = None
    working_tree_known = local_tasks is not None
    local_tasks = local_tasks or {}
    for name in paths.keys() | old_paths.keys():
        path, archived = paths.get(name, (None, False))
        text = published_text(sha, path) if path else None
        sections = parse_tasks(text, name)[1] if text is not None else []
        evidence[name] = {'publishedPath': path, 'archived': archived, 'sections': sections, 'tasks': {
            (task.get('vertex'), task['n']) for section in sections
            for task in section['items'] if task['done']
        }}
        # Только разница с общим предком отличает снятую в master задачу от новой местной.
        old_path, old_text = None, None
        if base == sha and path:
            evidence[name]['ancestorSections'] = sections
            old_path, old_text = path, text
        elif name in old_paths:
            old_path = old_paths[name][0]
            old_text = (text if old_path == path and git("diff", "--quiet", base, sha, "--", path).returncode == 0
                        else published_text(base, old_path))
            old = sections if old_text == text else parse_tasks(old_text, name)[1]
            evidence[name]['ancestorSections'] = old
            current = {(t.get('vertex'), t['n']) for s in sections for t in s['items']}
            evidence[name]['obsoleteTasks'] = {(t.get('vertex'), t['n']) for s in old for t in s['items']} - current
        if name in local_tasks and base:
            local_path, working = local_tasks[name]
            if not path and old_path and (local_path, working) == (old_path, old_text):
                evidence[name]['removedInMerge'] = True
            elif (old_path == path and old_text == text) or (local_path == path and working == text):
                # В master чеклист не менялся либо обе стороны уже совпадают.
                evidence[name]['mergedSections'] = changes[name]['sections']
            elif path and old_path and (local_path == path or old_path in (local_path, path)):
                try:
                    merged = preview_text_merge(working, old_text, text)
                except OSError:
                    task_merge_wait = task_merge_wait or f"Не удалось проверить слияние чеклиста {name}."
                else:
                    if merged is not None:
                        evidence[name]['mergedSections'] = parse_tasks(merged, name)[1]
        elif working_tree_known and base and name not in changes:
            if not old_path:
                evidence[name]['mergedSections'] = sections
            elif not path or (path == old_path and text == old_text):
                evidence[name]['removedInMerge'] = True
    if base:
        for name in local_tasks.keys() - evidence.keys():
            evidence[name] = {'mergedSections': changes[name]['sections']}
    epic = evidence.get('unf-00-epic', {})
    marked = set()
    for section in epic.get('sections', []):
        for task in section['items']:
            if task['done'] and (match := re.match(r'^\x60(unf-\d{2}-[a-z0-9-]+)\x60', task['text'])):
                marked.add(match[1])
    for name, change in evidence.items():
        change['epicDone'] = name in marked
    wait = version_wait(sha, confirmed_manual_patch) or task_merge_wait
    if not base and not wait:
        wait = "Не найден общий предок с origin/master. Обновите историю Git и рабочую ветку."
    if conditions and base:
        path = f"openspec/roadmap/{conditions}"
        new = git("show", f"{sha}:{path}")
        if new.returncode:
            if base == sha:
                return evidence, wait
            return evidence, wait or "Не удалось проверить условия дорожной карты в origin/master."
        known_changes = set(changes) | evidence.keys()
        new_config = config_by_change(json.loads(new.stdout)["changes"], known_changes)
        old_config = new_config
        merged_config = None
        if base != sha:
            old = git("show", f"{base}:{path}")
            old_config = config_by_change(json.loads(old.stdout)["changes"], known_changes) if old.returncode == 0 else {}
            if old.returncode == 0 and old.stdout != new.stdout:
                try:
                    if local_text is None:
                        local_text = (HERE / conditions).read_text(encoding="utf-8")
                    merged = preview_config_merge(local_text, old.stdout, new.stdout)
                except OSError as error:
                    return evidence, wait or f"Не удалось проверить слияние условий карты. {error}"
                except ValueError as error:
                    return evidence, wait or f"Некорректный JSON после слияния условий карты. {error}"
                if merged is not None:
                    merged_config = config_by_change(merged, known_changes)
        local_config = config_by_change(json.loads(local_text)["changes"], known_changes) if local_text is not None else {}
        for name in old_config.keys() | new_config.keys() | local_config.keys() | (merged_config or {}).keys():
            evidence.setdefault(name, {}).update(ancestorConfig=old_config.get(name, {}),
                                                 publishedConfig=new_config.get(name, {}))
            if merged_config is not None:
                evidence[name]['mergedConfig'] = merged_config.get(name, {})
    return evidence, wait


def read_why(path):
    if not path.is_file():
        return None
    proposal = path.read_text(encoding="utf-8-sig")
    match = re.search(r"^## Why[ \t]*\r?\n+(.*?)(?=\n\s*\n|\n## |\Z)", proposal, re.I | re.M | re.S)
    return " ".join(line.strip() for line in match[1].splitlines()) if match else None


def theme_roles():
    """Подставляет роли живой темы в автономный HTML, без сетевых зависимостей."""
    css = (HERE.parents[1] / "src/client/src/theme/md3-tokens.css").read_text(encoding="utf-8")
    blocks = re.findall(r"[^{}]+\{([^{}]+)\}", css)
    roles = {
        "paper": "surface-container-low", "sheet": "surface", "ink": "on-surface",
        "muted": "on-surface-variant", "rule": "outline-variant", "rule-strong": "outline",
        "accent": "primary", "accent-soft": "primary-container", "done": "success",
        "done-soft": "success-container", "warn": "warning", "warn-soft": "warning-container",
        "code-bg": "surface-container",
    }
    result = []
    for block in blocks[:2]:
        values = dict(re.findall(r"--md-(?:sys|ext)-color-([\w-]+):\s*([^;]+);", block))
        result.append(" ".join(f"--{name}: {values[role]};" for name, role in roles.items()))
    if len(result) != 2:
        raise ValueError("Нужны обе схемы темы MD3")
    return result


def build_page(stage, pattern, epics, conditions, title, lead, example, history):
    changes = {}
    local_tasks = {}
    for change_id, (path, archived) in sorted(change_dirs(pattern).items()):
        relative_path = path.relative_to(HERE.parents[1]).as_posix()
        if stage == "unf":
            text = (path / "tasks.md").read_text(encoding="utf-8-sig")
            local_tasks[change_id] = (relative_path + "/tasks.md", text)
            change_title, sections = parse_tasks(text, change_id)
        else:
            change_title, sections = read_tasks(path / "tasks.md", change_id)
        changes[change_id] = {
            "title": change_title,
            "sections": sections,
            "why": read_why(path / "proposal.md"),
            "archived": archived,
            "path": relative_path,
        }
        if stage == "unf":
            proposal = (path / "proposal.md").read_text(encoding="utf-8-sig")
            changes[change_id]["requirements"] = re.findall(r"\[(ONEC-Q?\d+)\]", proposal)
    if missing := epics - changes.keys():
        raise SystemExit(f"Для карты {stage} нужны tasks.md зонтиков: {', '.join(sorted(missing))}")

    config_text = (HERE / conditions).read_text(encoding="utf-8")
    config = json.loads(config_text)
    definitions = config["changes"]
    master, wait = (master_evidence(changes, config.get("confirmedManualPatch"), conditions, config_text, local_tasks)
                    if stage == "unf" else (None, None))
    if stage == "unf":
        for name, change in changes.items():
            if master is not None:
                state = master.get(name, {})
                change["archived"] = state.get("archived", False)
                change["archiveNeedsEpicMark"] = (name != "unf-00-epic" and change["archived"]
                                                   and not state.get("epicDone", False))
    attach_milestones(changes, definitions, (master or {}) if stage == "unf" else None, wait)
    payload = json.dumps({"stage": stage, "changes": changes, "claudeMarks": history,
                          "archiveStatusUnknown": stage == "unf" and master is None},
                         ensure_ascii=False, separators=(",", ":"))
    template = (HERE / "roadmap.html").read_text(encoding="utf-8")
    page = template.replace("__TITLE__", title).replace("__LEAD__", lead).replace("__EXAMPLE__", example)
    page = page.replace("__ROADMAP_DATA__", payload.replace("<", "\\u003c"))
    page = page.replace("__ROADMAP_SCRIPT__", (HERE / "roadmap.js").read_text(encoding="utf-8"))
    light, dark = theme_roles()
    page = page.replace("__LIGHT_THEME__", light).replace("__DARK_THEME__", dark)
    output = HERE / "dist" / f"roadmap-{stage}.html"
    output.parent.mkdir(exist_ok=True)
    with NamedTemporaryFile(dir=output.parent, delete=False) as draft:
        path = Path(draft.name)
    try:
        path.write_text(page, encoding="utf-8", newline="\n")
        path.replace(output)
    finally:
        path.unlink(missing_ok=True)
    print(output)


def main():
    history = json.loads((HERE / "claude-marks.json").read_text(encoding="utf-8"))["marks"]
    build_page("3-4", CHANGE, {"plan-00-epic", "work-00-epic"}, "milestones.json",
               "Дорожная карта этапов 3–4",
               "По одной работе Work и Plan параллельно; Work — приоритет. В привычном порядке зонтика под каждым change "
               "показаны отдельные вехи PR, их задачи и условия старта. Статусы читаются из OpenSpec, даты прежних отметок Claude сохранены.",
               "PLAN-7", history)
    build_page("5", MOBILE_CHANGE, {"mob-00-epic"}, "milestones-5.json",
               "Дорожная карта этапа 5",
               "Полевой API и приложение Android. История поставки, зависимости и результаты приёмки этапа.",
               "MOB-21", {})
    build_page("unf", UNF_CHANGE, {"unf-00-epic"}, "milestones-unf.json",
               "Синхронизация справочников с 1С УНФ",
               "Волны показывают параллельные работы. Фильтр готовности выводит все доступные PR. "
               "Для старта каждой вехи действуют её собственные условия.",
               "ONEC-31", {})


if __name__ == "__main__":
    main()
