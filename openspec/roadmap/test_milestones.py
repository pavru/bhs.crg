"""Проверки графа условий и сохранности задач и истории на реальной нарезке."""
import copy
import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from build import (CHANGE, MOBILE_CHANGE, UNF_CHANGE, change_dirs, git as roadmap_git,
                   master_evidence, parse_tasks, read_tasks)
from milestones import attach_milestones, select

HERE = Path(__file__).resolve().parent
WORK_25 = 'work-25-roles-e2e-violation'
WORK_25_1 = 'work-25-1-isolation-test-controls'


def load(pattern=CHANGE):
    result = {}
    for name, (path, archived) in change_dirs(pattern).items():
        title, sections = read_tasks(path / 'tasks.md', name)
        result[name] = {'title': title, 'sections': sections, 'archived': archived,
                        'path': path.relative_to(HERE.parents[1]).as_posix()}
    return result


def tasks(changes, name):
    return [t for s in changes[name]['sections'] for t in s['items']]


def confirm_steps(changes, master, name, *steps):
    confirmed = master.setdefault(name, {}).setdefault('tasks', set())
    vertices = {f'{name}#{step}' for step in steps}
    for task in tasks(changes, name):
        if task.get('vertex') in vertices:
            task['done'] = True
            confirmed.add((task['vertex'], task['n']))


def catalog_steps(changes, name):
    headings = next(s['prSteps'] for s in changes[name]['sections']
                    if any(title.startswith('PR 2A.') for title in s.get('prSteps', [])))
    return [title.split()[1].rstrip('.') for title in headings]


def steps_before(changes, name, step):
    order = catalog_steps(changes, name)
    return order[:order.index(step)]


def unf_without_progress():
    changes = load(UNF_CHANGE)
    definitions = json.loads((HERE / 'milestones-unf.json').read_text(encoding='utf-8'))['changes']
    for name, change in changes.items():
        change['archived'] = False
        for task in tasks(changes, name):
            task['done'] = False
    for config in definitions.values():
        for part in config['parts'].values():
            part.pop('pullRequest', None)
            part.pop('inProgress', None)
    return changes, definitions


def published_archives(*names):
    return {name: {'archived': True, 'epicDone': True} for name in names}


def example_change(name, *, done=False):
    check = 'x' if done else ' '
    return (f'# Новый change\n\n## 1. PR 1. Первый шаг\n\n'
            f'| `{name}#1` | `{name}#start` | Выполнить шаг |\n\n- [{check}] 1.1 Первый шаг.\n')


def combine_desk_steps(checklist):
    """Объединяем 2D с 2C, сохраняя обязательные архивы расписания и журнала."""
    desk = 'unf-14-operator-desk'
    lines = []
    for line in checklist.splitlines(keepends=True):
        if line.startswith((f'| `{desk}#2D` | ', '### PR 2D.')):
            continue
        if line.startswith(f'| `{desk}#2C` | '):
            line = line.replace('`unf-11-schedule` |', '`unf-11-schedule`, `unf-12-history` |', 1)
        if line.startswith(f'| `{desk}#accept-2` | '):
            line = line.replace(f', `{desk}#2D` |', ' |', 1)
        lines.append(line.replace(f'`{desk}#2D`', f'`{desk}#2C`'))
    return ''.join(lines)


def config_evidence(changes, local, ancestor, published, *checklists, archived=()):
    """Подставляем исходные редакции файла. Слияние выполняет настоящий Git."""
    local_tasks, task_files = {}, {}
    paths = {'base': [], 'published': []}
    for name, working, old, current in checklists:
        path = changes.get(name, {}).get('path', f'openspec/changes/{name}') + '/tasks.md'
        current_path = f'openspec/changes/archive/2026-12-19-{name}/tasks.md' if name in archived else path
        if working is not None:
            local_tasks[name] = (path, working)
        for revision, filename, content in (('base', path, old), ('published', current_path, current)):
            if content is not None:
                paths[revision].append(filename)
                task_files[f'{revision}:{filename}'] = content

    def git(*args):
        if args[0] == 'merge-file':
            return roadmap_git(*args)
        if args[0] == 'show':
            text = task_files.get(args[1], ancestor if args[1].startswith('base:') else published)
        elif args[0] == 'ls-tree':
            text = '\n'.join(paths[args[-3]])
        elif args[0] == 'diff':
            path = args[-1]
            changed = task_files[f'base:{path}'] != task_files[f'published:{path}']
            return subprocess.CompletedProcess(args, int(changed), '', '')
        else:
            text = {'rev-parse': 'published', 'merge-base': 'base'}[args[0]]
        return subprocess.CompletedProcess(args, 0, text, '')

    with patch('build.git', side_effect=git), patch('build.version_wait', return_value=None):
        return master_evidence(changes, conditions='milestones-unf.json', local_text=local, local_tasks=local_tasks)


class RoadmapTests(unittest.TestCase):
    def test_unf_parallel_start_and_cross_change_gates(self):
        changes, definitions = unf_without_progress()
        self.assertEqual(set(changes) - {'unf-00-epic'}, set(definitions))

        def ready():
            attach_milestones(changes, definitions)
            parts = [part for change in changes.values() for part in change.get('milestones', [])]
            for name, config in definitions.items():
                self.assertEqual(set(config['parts']), {str(p['number']) for p in changes[name]['milestones']})
            return {part['id'] for part in parts if part['state'] == 'ready'}

        self.assertEqual(ready(), {'unf-01-odata-contract#1', 'unf-02-system-catalogs#1', 'unf-04-access#1'})

    def test_unf_operator_desk_respects_pr_and_acceptance_order(self):
        changes, definitions = unf_without_progress()
        desk = 'unf-14-operator-desk'
        master = published_archives('unf-10-apply-refresh', 'unf-11-schedule')

        def ready():
            attach_milestones(changes, definitions, master)
            return changes[desk]['milestones'][1]['startable']

        confirm_steps(changes, master, desk, '1')
        self.assertEqual(ready(), [])
        confirm_steps(changes, master, desk, 'accept-1')
        self.assertEqual(ready(), ['2.11', '2.12'])
        confirm_steps(changes, master, desk, '2A')
        self.assertEqual(ready(), ['2.13', '2.14'])
        confirm_steps(changes, master, desk, '2B')
        changes['unf-12-history']['archived'] = True
        self.assertEqual(ready(), ['2.15', '2.16'])
        master['unf-12-history'] = {'archived': True}
        self.assertEqual(ready(), ['2.15', '2.16'])
        master.update(published_archives('unf-12-history'))
        self.assertEqual(ready(), ['2.15', '2.16', '2.17', '2.18'])
        confirm_steps(changes, master, desk, '2C', '2D')
        self.assertEqual(ready(), ['2.1', '2.2', '2.3'])

    def test_unf_history_requires_schedule_step_from_master(self):
        changes, definitions = unf_without_progress()
        history, schedule = 'unf-12-history', 'unf-11-schedule'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, history, '1', 'accept-1', '2A', '2B')
        confirm_steps(changes, master, schedule, '1', 'accept-1', '2A', '2B', '2C')
        confirm_steps(changes, {}, schedule, '2D')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[history]['milestones'][1]['startable'], [])

        confirm_steps(changes, master, schedule, '2D')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[history]['milestones'][1]['startable'], ['2.15', '2.16', '2.17', '2.18'])

        confirm_steps(changes, master, history, '2C', '2D')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[history]['milestones'][1]['startable'], [])
        confirm_steps(changes, master, schedule, '2E')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[history]['milestones'][1]['startable'], ['2.19', '2.20'])

    def test_unf_stale_pr_waits_for_new_prerequisite_from_master(self):
        changes, definitions = unf_without_progress()
        history, schedule = 'unf-12-history', 'unf-11-schedule'
        master = published_archives('unf-10-apply-refresh')
        published = copy.deepcopy(changes)
        confirm_steps(published, master, history, '1', 'accept-1', '2A', '2B', '2C', '2D')
        confirm_steps(published, master, schedule, '1', 'accept-1', '2A', '2B', '2C', '2D')
        master[history]['sections'] = published[history]['sections']
        master[schedule]['sections'] = published[schedule]['sections']
        edge = f'{schedule}#2E'
        old_prerequisites = next(deps for section in changes[history]['sections']
                                 for node, deps in section.get('vertices', []) if node == f'{history}#2E')
        old_prerequisites.remove(edge)

        def part():
            attach_milestones(changes, definitions, master)
            return changes[history]['milestones'][1]

        self.assertEqual(part()['startable'], [])
        self.assertEqual(part()['publishedWait'], {'2.19': [edge], '2.20': [edge]})
        confirm_steps(changes, {}, schedule, '2E')
        self.assertEqual(part()['startable'], [])
        confirm_steps(published, master, schedule, '2E')
        self.assertEqual(part()['startable'], ['2.19', '2.20'])

    def test_unf_stale_catalog_never_offers_old_task_after_removal_or_move(self):
        catalogs = 'unf-02-system-catalogs'
        for move, done in ((False, False), (True, True), (True, False)):
            with self.subTest(move=move, done=done):
                changes, definitions = unf_without_progress()
                published = copy.deepcopy(changes)
                master = {}
                moved = next(t for t in tasks(published, catalogs) if t['n'] == '2.79')
                original = (moved['vertex'], moved['n'])
                if move:
                    moved['vertex'] = f'{catalogs}#2L'
                else:
                    next(s for s in published[catalogs]['sections'] if moved in s['items'])['items'].remove(moved)
                confirm_steps(published, master, catalogs, '1', *steps_before(changes, catalogs, '2M'))
                if move and not done:
                    moved['done'] = False
                    master[catalogs]['tasks'].remove((moved['vertex'], moved['n']))
                master[catalogs].update(sections=published[catalogs]['sections'], obsoleteTasks={original})
                attach_milestones(changes, definitions, master)
                part = changes[catalogs]['milestones'][1]
                expected = [] if move and not done else ['2.29', '2.62', '2.65', '2.70', '2.30']
                self.assertEqual(part['startable'], expected)
                self.assertTrue(next(t for t in tasks(changes, catalogs) if t['n'] == '2.79')['obsolete'])

    def test_unf_stale_catalog_uses_reordered_steps_from_master(self):
        changes, definitions = unf_without_progress()
        name = 'unf-02-system-catalogs'
        master = {}
        published = copy.deepcopy(changes)
        original = changes[name]['sections']
        sections = published[name]['sections']
        steps = next(s['prSteps'] for s in sections if any(h.startswith('PR 2K.') for h in s.get('prSteps', [])))
        k = next(i for i, title in enumerate(steps) if title.startswith('PR 2K.'))
        steps[k], steps[k + 1] = steps[k + 1], steps[k]
        confirm_steps(published, master, name, '1', *steps_before(changes, name, '2K'))
        master[name].update(sections=sections, ancestorSections=original)
        baseline = copy.deepcopy(definitions[name])
        baseline.pop('sequentialSteps')
        with_note = copy.deepcopy(baseline)
        with_note['parts']['2']['note'] = 'Уточнение к плану без изменения условий'
        for configs in ({}, {'ancestorConfig': baseline, 'publishedConfig': baseline},
                        {'ancestorConfig': baseline, 'publishedConfig': with_note}):
            with self.subTest(has_snapshot=bool(configs), note=configs.get('publishedConfig') == with_note):
                master[name].update(configs)
                attach_milestones(changes, definitions, master)
                part = changes[name]['milestones'][1]
                self.assertEqual(part['startable'], ['2.27', '2.61', '2.28'])
                self.assertTrue(part['publishedSteps'][k].startswith('PR 2L.'))
                self.assertTrue(part['publishedSteps'][k + 1].startswith('PR 2K.'))

    def test_unf_local_reordering_does_not_inherit_unchanged_master_edges(self):
        changes, definitions = unf_without_progress()
        name = 'unf-02-system-catalogs'
        master = {}
        published = copy.deepcopy(changes)
        confirm_steps(published, master, name, '1', *steps_before(published, name, '2K'))
        sections = published[name]['sections']
        master[name].update(sections=sections, ancestorSections=sections)

        local_steps = next(s['prSteps'] for s in changes[name]['sections']
                           if any(h.startswith('PR 2K.') for h in s.get('prSteps', [])))
        k = next(i for i, title in enumerate(local_steps) if title.startswith('PR 2K.'))
        local_steps[k], local_steps[k + 1] = local_steps[k + 1], local_steps[k]
        baseline = copy.deepcopy(definitions[name])
        baseline.pop('sequentialSteps')
        note = copy.deepcopy(baseline)
        note['parts']['2']['note'] = 'Уточнение после публикации'

        for configs in ({}, {'ancestorConfig': baseline, 'publishedConfig': note}):
            with self.subTest(has_note=bool(configs)):
                master[name].update(configs)
                attach_milestones(changes, definitions, master)
                part = changes[name]['milestones'][1]
                self.assertEqual(part['startable'], ['2.27', '2.61', '2.28'])
                self.assertNotIn('versionWait', part)

    def test_unf_independent_reorders_wait_for_one_sequence(self):
        changes, definitions = unf_without_progress()
        name = 'unf-02-system-catalogs'
        ancestor = copy.deepcopy(changes)
        published = copy.deepcopy(changes)

        def swap(plan, step):
            headings = next(s['prSteps'] for s in plan[name]['sections']
                            if any(h.startswith(f'PR {step}.') for h in s.get('prSteps', [])))
            at = next(i for i, h in enumerate(headings) if h.startswith(f'PR {step}.'))
            headings[at], headings[at + 1] = headings[at + 1], headings[at]

        swap(published, '2K')
        swap(changes, '2M')
        master = {}
        confirm_steps(published, master, name, '1', *steps_before(published, name, '2K'))
        master[name].update(ancestorSections=ancestor[name]['sections'], sections=published[name]['sections'])

        attach_milestones(changes, definitions, master)
        part = changes[name]['milestones'][1]
        self.assertEqual(part['startable'], [])
        self.assertIn('Согласуйте последовательность', part['versionWait'])
        self.assertEqual(changes['unf-14-operator-desk']['milestones'][0].get('versionWait'), None)

        # После согласования порядка 2J → 2L → 2K → 2N → 2M ждём только 2K.
        swap(changes, '2K')
        master[name]['ancestorSections'] = published[name]['sections']
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[name]['milestones'][1]['startable'], ['2.25', '2.79', '2.26'])

    def test_unf_published_edges_expose_cycles_through_archives_and_new_vertices(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        for through_archive in (True, False):
            with self.subTest(through_archive=through_archive):
                changes, definitions = unf_without_progress()
                ancestor = copy.deepcopy(changes)
                published = copy.deepcopy(changes)

                def graph(plan, name):
                    return next(s['vertices'] for s in plan[name]['sections'] if s.get('vertices'))

                next(deps for node, deps in graph(changes, packages) if node == f'{packages}#1').append(f'{desk}#1')
                if through_archive:
                    ref = packages
                else:
                    ref = f'{packages}#1B'
                    graph(published, packages).append((ref, [f'{packages}#1']))
                    next(s for s in published[packages]['sections'] if any(t['n'] == '1.1' for t in s['items']))['items'].append(
                        {'n': '1.5', 'vertex': ref, 'done': False})
                next(deps for node, deps in graph(published, desk) if node == f'{desk}#1').append(ref)
                master = published_archives('unf-10-apply-refresh')
                for name in (packages, desk):
                    master[name] = {'ancestorSections': ancestor[name]['sections'],
                                    'sections': published[name]['sections']}
                attach_milestones(changes, definitions, master)
                for name in (packages, desk):
                    part = changes[name]['milestones'][0]
                    self.assertEqual(part['state'], 'waiting')
                    self.assertEqual(part['startable'], [])
                    self.assertIn('Циклическое условие старта', part['versionWait'])
                    self.assertIn(packages, part['versionWait'])
                    self.assertIn(desk, part['versionWait'])

    def test_unf_published_cycles_keep_local_after_task_scope(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        published = copy.deepcopy(changes)
        graph = next(s['vertices'] for s in published[desk]['sections'] if s.get('vertices'))
        next(deps for node, deps in graph if node == f'{desk}#1').append(f'{packages}#1')
        master = published_archives('unf-10-apply-refresh')
        master[desk] = {'ancestorSections': changes[desk]['sections'], 'sections': published[desk]['sections']}
        after = {'ref': desk, 'tasks': ['1.1'], 'for': ['2.11']}
        definitions[packages]['after'].append(after)
        attach_milestones(changes, definitions, master)
        first = changes[packages]['milestones'][0]
        self.assertEqual(first['startable'], ['1.1', '1.2', '1.4'])
        self.assertNotIn('versionWait', first)

        after['for'] = ['1.1']
        attach_milestones(changes, definitions, master)
        first = changes[packages]['milestones'][0]
        self.assertEqual(first['startable'], [])
        self.assertIn('Циклическое условие старта', first['versionWait'])

    def test_unf_published_after_can_close_cycle_without_new_pr_edges(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        for rule in (packages, {'ref': packages, 'tasks': ['1.1'], 'for': ['1.1']}):
            with self.subTest(rule=rule):
                changes, definitions = unf_without_progress()
                graph = next(s['vertices'] for s in changes[packages]['sections'] if s.get('vertices'))
                next(deps for node, deps in graph if node == f'{packages}#1').append(f'{desk}#1')
                master = published_archives('unf-10-apply-refresh')
                before = copy.deepcopy(definitions[desk])
                current = copy.deepcopy(before)
                current['after'].append(rule)
                master[desk] = {'ancestorConfig': before, 'publishedConfig': current}
                for archived in (False, True):
                    with self.subTest(archived=archived):
                        master[packages] = {'archived': archived, 'epicDone': archived}
                        attach_milestones(changes, definitions, master)
                        for name in (packages, desk):
                            part = changes[name]['milestones'][0]
                            self.assertEqual(part['state'], 'waiting')
                            self.assertEqual(part['startable'], [])
                            self.assertIn('Циклическое условие старта', part['versionWait'])
                            self.assertIn(packages, part['versionWait'])
                            self.assertIn(desk, part['versionWait'])

        current['after'][-1]['for'] = ['2.11']
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[desk]['milestones'][0]['startable'], ['1.1', '1.2', '1.4'])
        self.assertNotIn('versionWait', changes[desk]['milestones'][0])

    def test_unf_reopened_early_sequential_task_blocks_later_pr_after_merged_step(self):
        changes, definitions = unf_without_progress()
        name = 'unf-02-system-catalogs'
        master = {}
        confirm_steps(changes, master, name, '1', '2A', '2B')
        published = copy.deepcopy(changes)
        reopened = next(t for t in tasks(published, name) if t['n'] == '2.5')
        reopened['done'] = False
        master[name]['tasks'].remove((reopened['vertex'], reopened['n']))
        master[name].update(sections=published[name]['sections'], ancestorSections=changes[name]['sections'])

        attach_milestones(changes, definitions, master)
        part = changes[name]['milestones'][1]
        self.assertEqual(part['reopenedTasks'], ['2.5'])
        self.assertEqual(part['startable'], [])
        attach_milestones(published, definitions, master)
        self.assertEqual(published[name]['milestones'][1]['startable'], ['2.5'])

        confirm_steps(published, master, name, '2A')
        attach_milestones(published, definitions, master)
        next_step = catalog_steps(published, name)[2]
        expected = [t['n'] for t in tasks(published, name) if t.get('vertex') == f'{name}#{next_step}']
        self.assertEqual(published[name]['milestones'][1]['startable'], expected)

    def test_unf_published_after_on_unseen_task_can_close_cycle(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        local = next(s['vertices'] for s in changes[packages]['sections'] if s.get('vertices'))
        next(deps for node, deps in local if node == f'{packages}#1').append(f'{desk}#1')
        sections = copy.deepcopy(changes[desk]['sections'])
        first = next(s for s in sections if any(t['n'] == '1.1' for t in s['items']))
        first['items'].append({'n': '1.5', 'vertex': f'{desk}#1', 'done': False})
        base = copy.deepcopy(definitions[desk])
        published = copy.deepcopy(base)
        published['parts']['1']['after'].append({'ref': packages, 'tasks': ['1.1'], 'for': ['1.5']})
        master = published_archives('unf-10-apply-refresh')
        master[desk] = {'sections': sections, 'ancestorSections': changes[desk]['sections'],
                        'ancestorConfig': base, 'publishedConfig': published}

        attach_milestones(changes, definitions, master)
        part = changes[desk]['milestones'][0]
        self.assertIn('Циклическое условие старта', part['versionWait'])
        self.assertIn(f'{desk}:1.5', part['versionWait'])

    def test_unf_published_after_on_unseen_milestone_can_close_cycle(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        ancestor_sections = copy.deepcopy(changes[packages]['sections'])
        local = next(s['vertices'] for s in changes[packages]['sections'] if s.get('vertices'))
        next(deps for node, deps in local if node == f'{packages}#1').append(f'{desk}#1')
        published_sections = copy.deepcopy(ancestor_sections)
        published_sections.append({'title': '4. PR 4. Проверка в master',
                                   'items': [{'n': '4.5', 'vertex': f'{packages}#4', 'done': False}],
                                   'vertices': [(f'{packages}#4', [f'{packages}#1'])]})
        base = copy.deepcopy(definitions[desk])
        published = copy.deepcopy(base)
        published['after'].append({'ref': f'{packages}#4', 'for': ['1.1']})
        master = published_archives('unf-10-apply-refresh')
        master[packages] = {'ancestorSections': ancestor_sections, 'sections': published_sections}
        master[desk] = {'ancestorConfig': base, 'publishedConfig': published}

        attach_milestones(changes, definitions, master)
        part = changes[desk]['milestones'][0]
        self.assertIn('Циклическое условие старта', part['versionWait'])
        self.assertIn(f'{packages}:4.5', part['versionWait'])

    def test_unf_unseen_or_relocated_task_keeps_local_after(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        for moved in (False, True):
            with self.subTest(moved=moved):
                changes, local = unf_without_progress()
                base = copy.deepcopy(local)
                published = copy.deepcopy(local)
                path = HERE.parents[1] / changes[desk]['path'] / 'tasks.md'
                checklist = path.read_text(encoding='utf-8')
                task = '- [ ] 1.5 Проверить совместимость.\n'
                destination = '- [ ] 2.11 ' if moved else '- [ ] 1.4 '
                upstream = checklist.replace(destination, task + destination, 1)
                rule = {'ref': packages, 'tasks': ['1.1']}
                if moved:
                    checklist = checklist.replace('- [ ] 1.4 ', task + '- [ ] 1.4 ', 1)
                    changes[desk]['sections'] = parse_tasks(checklist, desk)[1]
                    rule['for'] = ['1.5']
                local[desk]['after'].append(rule)
                published[packages]['after'].append({'ref': desk, 'tasks': ['1.5'], 'for': ['1.1']})
                master = published_archives('unf-10-apply-refresh')
                for name in (desk, packages):
                    sections = changes[name]['sections']
                    master[name] = {'sections': parse_tasks(upstream, desk)[1] if name == desk else sections,
                                    'ancestorSections': sections, 'ancestorConfig': base[name],
                                    'publishedConfig': published[name]}
                if moved:
                    master[desk]['obsoleteTasks'] = {(f'{desk}#1', '1.5')}

                attach_milestones(changes, local, master)
                independent = changes['unf-01-odata-contract']['milestones'][0]
                self.assertEqual(independent['startable'], [])
                self.assertIn(f'{desk}:1.5', independent['versionWait'])
                self.assertIn(f'{packages}:1.1', independent['versionWait'])

    def test_unf_published_transfer_to_existing_pr_can_close_cycle(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        path = HERE.parents[1] / changes[desk]['path'] / 'tasks.md'
        checklist = path.read_text(encoding='utf-8')
        task = '- [ ] 1.5 Проверить совместимость.\n'
        _, before = parse_tasks(checklist.replace('- [ ] 1.4 ', task + '- [ ] 1.4 ', 1), desk)
        _, after = parse_tasks(checklist.replace('- [ ] 2.11 ', task + '- [ ] 2.11 ', 1), desk)
        for sections in (before, after):
            deps = next(deps for section in sections for node, deps in section.get('vertices', ())
                        if node == f'{desk}#2A')
            deps.append(f'{packages}#1')
        changes[desk]['sections'] = before
        local[packages]['after'].append({'ref': desk, 'tasks': ['1.5'], 'for': ['1.1']})
        master = published_archives('unf-10-apply-refresh')
        master[desk] = {'ancestorSections': before, 'sections': before}
        attach_milestones(changes, local, master)
        self.assertEqual(changes['unf-01-odata-contract']['milestones'][0]['state'], 'ready')

        master[desk].update(sections=after, obsoleteTasks={(f'{desk}#1', '1.5')})
        attach_milestones(changes, local, master)
        independent = changes['unf-01-odata-contract']['milestones'][0]
        self.assertEqual(independent['startable'], [])
        self.assertIn(f'{desk}:1.5', independent['versionWait'])
        self.assertIn(f'{packages}:1.1', independent['versionWait'])

    def test_unf_common_task_keeps_pr_dependencies_after_checklist_update(self):
        schedule, history = 'unf-11-schedule', 'unf-12-history'
        changes, local = unf_without_progress()
        local[history]['parts']['2']['tasks'] = ['2.']
        ancestor = copy.deepcopy(local)
        path = HERE.parents[1] / changes[history]['path'] / 'tasks.md'
        checklist = path.read_text(encoding='utf-8')
        item = '- [ ] 1.5 Проверить совместимость.\n'
        _, published = parse_tasks(checklist.replace('- [ ] 2.17 ', item + '- [ ] 2.17 ', 1), history)
        owner = next(t['vertex'] for s in published for t in s['items'] if t['n'] == '1.5')
        self.assertEqual(owner, f'{history}#2D')
        master = published_archives('unf-10-apply-refresh')
        for name in (schedule, history):
            master[name] = {'sections': published if name == history else changes[name]['sections'],
                            'ancestorSections': changes[name]['sections'],
                            'ancestorConfig': ancestor[name], 'publishedConfig': ancestor[name]}
        local[schedule]['after'].append({'ref': history, 'tasks': ['1.'], 'for': ['2.17']})
        for stage in ('stale', 'checklist', 'synced'):
            with self.subTest(stage=stage):
                if stage == 'checklist':
                    changes[history]['sections'] = copy.deepcopy(published)
                if stage == 'synced':
                    master[history]['ancestorSections'] = published
                    synced = copy.deepcopy(local[schedule])
                    master[schedule].update(ancestorConfig=synced, publishedConfig=synced)
                attach_milestones(changes, local, master)
                if stage != 'stale':
                    self.assertIn('1.5', changes[history]['commonTasks'])
                independent = changes['unf-01-odata-contract']['milestones'][0]
                self.assertEqual(independent['startable'], [])
                self.assertIn(f'{history}:1.5', independent['versionWait'])
                self.assertIn(f'{schedule}:2.17', independent['versionWait'])

        local[schedule]['after'].pop()
        attach_milestones(changes, local, master)
        self.assertEqual(changes['unf-01-odata-contract']['milestones'][0]['state'], 'ready')

    def test_unf_completed_common_task_keeps_cycle_for_equivalent_after_selectors(self):
        schedule, history = 'unf-11-schedule', 'unf-12-history'
        changes, definitions = unf_without_progress()
        definitions[history]['parts']['2']['tasks'] = ['2.']
        path = HERE.parents[1] / changes[history]['path'] / 'tasks.md'
        checklist = path.read_text(encoding='utf-8')
        item = '- [x] 1.5 Проверить совместимость.\n'
        _, published = parse_tasks(checklist.replace('- [ ] 2.17 ', item + '- [ ] 2.17 ', 1), history)
        master = published_archives('unf-10-apply-refresh')
        for name in (schedule, history):
            sections = published if name == history else copy.deepcopy(changes[name]['sections'])
            completed = {f'{name}#{step}' for step in ('1', 'accept-1', '2A', '2B', '2C', '2D')}
            for section in sections:
                for task in section['items']:
                    task['done'] = task.get('vertex') in completed
            master[name] = {'ancestorSections': sections, 'ancestorConfig': definitions[name],
                            'publishedConfig': definitions[name]}

        numbers = ['1.1', '1.2', '1.3', '1.4', '1.5']
        for reopen_history in (False, True):
            reopened = {(schedule, '2.17')}
            if reopen_history:
                reopened.add((history, '1.1'))
            for name in (schedule, history):
                master[name]['sections'] = copy.deepcopy(master[name]['ancestorSections'])
                confirmed = set()
                for section in master[name]['sections']:
                    for task in section['items']:
                        if (name, task['n']) in reopened:
                            task['done'] = False
                        if task['done']:
                            confirmed.add((task.get('vertex'), task['n']))
                master[name]['tasks'] = confirmed
            for selectors in ([['1.']], [numbers], [[n] for n in numbers], [['1.1', '1.2']], [['1.1'], ['1.2']]):
                local = copy.deepcopy(definitions)
                for tasks in selectors:
                    local[schedule]['after'].append({'ref': history, 'tasks': tasks, 'for': ['2.17']})
                for synced in (False, True):
                    with self.subTest(reopen_history=reopen_history, selectors=selectors, synced=synced):
                        plan = copy.deepcopy(changes)
                        plan[schedule]['sections'] = copy.deepcopy(master[schedule]['sections'])
                        if synced:
                            plan[history]['sections'] = copy.deepcopy(master[history]['sections'])
                        attach_milestones(plan, local, master)
                        phase = plan[schedule]['milestones'][1]
                        if any('1.' in group or '1.5' in group for group in selectors):
                            self.assertEqual(phase['startable'], [])
                            self.assertIn(f'{schedule}:2.17', phase['versionWait'])
                            self.assertIn(f'{history}:1.5', phase['versionWait'])
                        else:
                            # При отсутствии обратного пути готовность зависит от выполнения 1.1.
                            self.assertNotIn('versionWait', phase)
                            self.assertEqual(phase['startable'], [] if reopen_history else ['2.17'])

    def test_unf_task_moved_to_common_checklist_stops_applying_after(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        ancestor = copy.deepcopy(local)
        published = copy.deepcopy(local)
        published[desk]['parts']['1']['tasks'] = ['1.1', '1.2', '1.4']
        published[packages]['after'].append({'ref': desk, 'tasks': ['1.3'], 'for': ['1.1']})
        local[desk]['after'].append({'ref': packages, 'tasks': ['1.1'], 'for': ['1.3']})
        master = published_archives('unf-10-apply-refresh')
        for name in (desk, packages):
            sections = changes[name]['sections']
            master[name] = {'sections': sections, 'ancestorSections': sections,
                            'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}

        attach_milestones(changes, local, master)
        independent = changes['unf-01-odata-contract']['milestones'][0]
        self.assertEqual(independent['state'], 'ready')
        self.assertNotIn('versionWait', independent)
        self.assertEqual(changes[packages]['milestones'][0]['startable'], ['1.2', '1.4'])

    def test_unf_new_task_respects_locally_removed_milestone_after(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        base = copy.deepcopy(local)
        base[desk]['parts']['1']['after'].append({'ref': packages, 'tasks': ['1.1']})
        local[packages]['after'].append({'ref': f'{desk}#1', 'for': ['1.1']})
        sections = copy.deepcopy(changes[desk]['sections'])
        first = next(s for s in sections if any(t['n'] == '1.1' for t in s['items']))
        first['items'].append({'n': '1.5', 'vertex': f'{desk}#1', 'done': False})
        master = published_archives('unf-10-apply-refresh')
        master[desk] = {'sections': sections, 'ancestorSections': changes[desk]['sections'],
                        'ancestorConfig': base[desk], 'publishedConfig': base[desk]}
        attach_milestones(changes, local, master)
        self.assertEqual(changes['unf-01-odata-contract']['milestones'][0]['state'], 'ready')
        self.assertEqual(changes[packages]['milestones'][0]['startable'], ['1.2', '1.4'])

    def test_unf_after_uses_local_selector_for_new_published_task(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        for prerequisite in (False, True):
            for widened in (False, True):
                for updated_checklist in (False, True):
                    with self.subTest(prerequisite=prerequisite, widened=widened, updated=updated_checklist):
                        changes, local = unf_without_progress()
                        narrow = ['1.1', '1.2', '1.3', '1.4']
                        local[desk]['parts']['1']['tasks'] = narrow if widened else ['1.']
                        ancestor = copy.deepcopy(local)
                        published = copy.deepcopy(local)
                        local[desk]['parts']['1']['tasks'] = ['1.'] if widened else narrow
                        if prerequisite:
                            local[packages]['after'].append({'ref': f'{desk}#1', 'for': ['1.1']})
                            published[desk]['after'].append({'ref': packages, 'tasks': ['1.1'], 'for': ['1.5']})
                        else:
                            local[desk]['parts']['1']['after'].append({'ref': packages, 'tasks': ['1.1']})
                            published[packages]['after'].append({'ref': desk, 'tasks': ['1.5'], 'for': ['1.1']})

                        old_sections = changes[desk]['sections']
                        path = HERE.parents[1] / changes[desk]['path'] / 'tasks.md'
                        checklist = path.read_text(encoding='utf-8')
                        item = '- [ ] 1.5 Проверить совместимость.\n'
                        _, new_sections = parse_tasks(checklist.replace('- [ ] 1.4 ', item + '- [ ] 1.4 ', 1), desk)
                        master = published_archives('unf-10-apply-refresh')
                        for name, before, after in ((desk, old_sections, new_sections),
                                                    (packages, changes[packages]['sections'], changes[packages]['sections'])):
                            master[name] = {'sections': after, 'ancestorSections': before,
                                            'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
                        if updated_checklist:
                            changes[desk]['sections'] = copy.deepcopy(new_sections)

                        attach_milestones(changes, local, master)
                        independent = changes['unf-01-odata-contract']['milestones'][0]
                        if widened:
                            self.assertEqual(independent['startable'], [])
                            self.assertIn(f'{packages}:1.1', independent['versionWait'])
                            self.assertIn(f'{desk}:1.5', independent['versionWait'])
                        else:
                            self.assertEqual(independent['state'], 'ready')
                            self.assertNotIn('versionWait', independent)

    def test_unf_after_uses_published_selector_for_new_local_task(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        for prerequisite in (False, True):
            for widened in (False, True):
                with self.subTest(prerequisite=prerequisite, widened=widened):
                    changes, local = unf_without_progress()
                    # Приёмка 1.3 сама ждёт PR 1. Здесь проверяем прямое условие вехи.
                    narrow = ['1.1', '1.2', '1.4']
                    local[desk]['parts']['1']['tasks'] = narrow if widened else ['1.']
                    ancestor = copy.deepcopy(local)
                    published = copy.deepcopy(local)
                    published[desk]['parts']['1']['tasks'] = ['1.'] if widened else narrow
                    if prerequisite:
                        published[packages]['after'].append({'ref': f'{desk}#1', 'for': ['1.1']})
                        local[desk]['after'].append({'ref': packages, 'tasks': ['1.1'], 'for': ['1.5']})
                    else:
                        published[desk]['parts']['1']['after'].append({'ref': packages, 'tasks': ['1.1']})
                        local[packages]['after'].append({'ref': desk, 'tasks': ['1.5'], 'for': ['1.1']})

                    master = published_archives('unf-10-apply-refresh')
                    for name in (desk, packages):
                        sections = changes[name]['sections']
                        master[name] = {'sections': sections, 'ancestorSections': sections,
                                        'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
                    path = HERE.parents[1] / changes[desk]['path'] / 'tasks.md'
                    checklist = path.read_text(encoding='utf-8')
                    item = '- [ ] 1.5 Проверить совместимость.\n'
                    _, changes[desk]['sections'] = parse_tasks(
                        checklist.replace('- [ ] 1.4 ', item + '- [ ] 1.4 ', 1), desk)

                    attach_milestones(changes, local, master)
                    independent = changes['unf-01-odata-contract']['milestones'][0]
                    if widened:
                        self.assertEqual(independent['startable'], [])
                        self.assertIn(f'{packages}:1.1', independent['versionWait'])
                        self.assertIn(f'{desk}:1.5', independent['versionWait'])
                    else:
                        self.assertEqual(independent['state'], 'ready')
                        self.assertNotIn('versionWait', independent)

    def test_unf_moved_task_keeps_local_selector_after_checklist_update(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        ancestor = copy.deepcopy(local)
        published = copy.deepcopy(local)
        local[packages]['parts']['2']['tasks'] = ['2.']
        local[packages]['parts']['3']['tasks'] = ['3.']
        local[packages]['parts']['2']['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['2.1']})
        published[desk]['after'].append({'ref': packages, 'tasks': ['2.1'], 'for': ['1.1']})
        path = HERE.parents[1] / changes[packages]['path'] / 'tasks.md'
        checklist = path.read_text(encoding='utf-8')
        line = next(row for row in checklist.splitlines(keepends=True) if row.startswith('- [ ] 2.1 '))
        moved = checklist.replace(line, '', 1).replace('- [ ] 3.11 ', line + '- [ ] 3.11 ', 1)
        _, new_sections = parse_tasks(moved, packages)
        master = published_archives('unf-10-apply-refresh')
        for name in (packages, desk):
            before = changes[name]['sections']
            master[name] = {'sections': new_sections if name == packages else before, 'ancestorSections': before,
                            'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
        master[packages]['obsoleteTasks'] = {(f'{packages}#accept-2', '2.1')}
        for updated_checklist in (False, True):
            with self.subTest(updated_checklist=updated_checklist):
                if updated_checklist:
                    changes[packages]['sections'] = copy.deepcopy(new_sections)
                attach_milestones(changes, local, master)
                independent = changes['unf-01-odata-contract']['milestones'][0]
                self.assertEqual(independent['startable'], [])
                self.assertIn(f'{packages}:2.1', independent['versionWait'])
                self.assertIn(f'{desk}:1.1', independent['versionWait'])

    def test_unf_local_checklist_move_applies_published_selector_removal(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        local[packages]['parts']['2']['tasks'] = ['2.']
        local[packages]['parts']['3']['tasks'] = ['3.']
        ancestor = copy.deepcopy(local)
        published = copy.deepcopy(local)
        del published[packages]['parts']['2']['tasks']
        del published[packages]['parts']['3']['tasks']
        published[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['2.1']})
        local[desk]['after'].append({'ref': f'{packages}#2', 'for': ['1.1']})
        master = published_archives('unf-10-apply-refresh')
        for name in (packages, desk):
            before = changes[name]['sections']
            master[name] = {'sections': before, 'ancestorSections': before,
                            'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
        path = HERE.parents[1] / changes[packages]['path'] / 'tasks.md'
        checklist = path.read_text(encoding='utf-8')
        line = next(row for row in checklist.splitlines(keepends=True) if row.startswith('- [ ] 2.1 '))
        moved = checklist.replace(line, '', 1).replace('- [ ] 3.11 ', line + '- [ ] 3.11 ', 1)
        _, changes[packages]['sections'] = parse_tasks(moved, packages)

        attach_milestones(changes, local, master)
        independent = changes['unf-01-odata-contract']['milestones'][0]
        self.assertEqual(independent['state'], 'ready')
        self.assertNotIn('versionWait', independent)

    def test_unf_published_after_uses_published_scope_of_existing_milestone(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        for narrowing in (True, False):
            with self.subTest(narrowing=narrowing):
                changes, definitions = unf_without_progress()

                def assign(config, reduced):
                    config['parts']['1']['tasks'] = ['1.1', '1.2', '1.4'] if reduced else ['1.']
                    config['parts']['2']['tasks'] = ['1.3', '2.'] if reduced else ['2.']

                assign(definitions[packages], not narrowing)
                ancestor = copy.deepcopy(definitions)
                published = copy.deepcopy(ancestor)
                assign(published[packages], narrowing)
                published[desk]['after'].append({'ref': f'{packages}#1', 'for': ['1.1']})
                definitions[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['1.3']})

                master = published_archives('unf-10-apply-refresh')
                for name in (packages, desk):
                    master[name] = {'sections': copy.deepcopy(changes[name]['sections']),
                                    'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
                attach_milestones(changes, definitions, master)
                independent = changes['unf-01-odata-contract']['milestones'][0]
                if narrowing:
                    self.assertEqual(independent['state'], 'ready')
                    self.assertNotIn('versionWait', independent)
                    self.assertEqual(changes[desk]['milestones'][0]['startable'], ['1.2', '1.4'])
                else:
                    self.assertEqual(independent['state'], 'waiting')
                    self.assertIn('Циклическое условие старта', independent['versionWait'])
                    self.assertIn(f'{packages}:1.3', independent['versionWait'])
                    self.assertIn(f'{desk}:1.1', independent['versionWait'])

    def test_unf_unchanged_published_after_detects_cycle_when_milestone_expands(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        definitions[packages]['parts']['1']['tasks'] = ['1.1', '1.2', '1.4']
        definitions[packages]['parts']['2']['tasks'] = ['1.3', '2.']
        definitions[desk]['after'].append({'ref': f'{packages}#1', 'for': ['1.1']})
        ancestor = copy.deepcopy(definitions)
        published = copy.deepcopy(ancestor)
        published[packages]['parts']['1']['tasks'] = ['1.']
        published[packages]['parts']['2']['tasks'] = ['2.']
        definitions[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['1.3']})
        master = published_archives('unf-10-apply-refresh')
        for name in (packages, desk):
            sections = copy.deepcopy(changes[name]['sections'])
            master[name] = {'sections': sections, 'ancestorSections': sections,
                            'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}

        attach_milestones(changes, definitions, master)
        part = changes[desk]['milestones'][0]
        self.assertEqual(part['startable'], [])
        self.assertIn('Циклическое условие старта', part['versionWait'])
        self.assertIn(f'{packages}:1.3', part['versionWait'])
        self.assertIn(f'{desk}:1.1', part['versionWait'])

        # Та же ссылка при неизменном составе предшественника цикла не создаёт.
        master[packages]['publishedConfig'] = ancestor[packages]
        attach_milestones(changes, definitions, master)
        part = changes[desk]['milestones'][0]
        self.assertEqual(part['startable'], ['1.2', '1.4'])
        self.assertNotIn('versionWait', part)

    def test_unf_after_uses_replanned_scope_of_predecessor(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        reduced = {'1': ['1.1', '1.2', '1.4'], '2': ['1.3', '2.']}
        full = {'1': ['1.'], '2': ['2.']}
        for published_move in (True, False):
            for narrowing in (True, False):
                with self.subTest(published_move=published_move, narrowing=narrowing):
                    changes, local = unf_without_progress()
                    for part, members in (full if narrowing else reduced).items():
                        local[packages]['parts'][part]['tasks'] = members
                    ancestor = copy.deepcopy(local)
                    published = copy.deepcopy(local)
                    moved, other = (published, local) if published_move else (local, published)
                    for part, members in (reduced if narrowing else full).items():
                        moved[packages]['parts'][part]['tasks'] = members
                    moved[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['1.3']})
                    other[desk]['after'].append({'ref': f'{packages}#1', 'for': ['1.1']})

                    master = published_archives('unf-10-apply-refresh')
                    for name in (packages, desk):
                        sections = copy.deepcopy(changes[name]['sections'])
                        master[name] = {'sections': sections, 'ancestorSections': sections,
                                        'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
                    attach_milestones(changes, local, master)
                    independent = changes['unf-01-odata-contract']['milestones'][0]
                    if narrowing:
                        self.assertEqual(independent['state'], 'ready')
                        self.assertNotIn('versionWait', independent)
                    else:
                        self.assertEqual(independent['state'], 'waiting')
                        self.assertIn(f'{packages}:1.3', independent['versionWait'])
                        self.assertIn(f'{desk}:1.1', independent['versionWait'])

    def test_unf_after_does_not_restore_task_moved_in_local_checklist(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        ancestor = copy.deepcopy(local)
        published = copy.deepcopy(local)
        work = (HERE.parents[1] / changes[packages]['path'] / 'tasks.md').read_text(encoding='utf-8')
        item = '- [ ] 1.5 Проверить сведения о совместимости.\n'
        _, before = parse_tasks(work.replace('- [ ] 1.4 ', item + '- [ ] 1.4 ', 1), packages)
        _, changes[packages]['sections'] = parse_tasks(work.replace('- [ ] 2.11 ', item + '- [ ] 2.11 ', 1), packages)
        old_task = next(t for section in before for t in section['items'] if t['n'] == '1.5')
        moved_task = next(t for t in tasks(changes, packages) if t['n'] == '1.5')
        self.assertEqual(old_task['vertex'], f'{packages}#1')
        self.assertEqual(moved_task['vertex'], f'{packages}#2A')
        local[desk]['after'].append({'ref': f'{packages}#1', 'for': ['1.1']})
        published[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['1.5']})
        master = published_archives('unf-10-apply-refresh')
        for name, sections in ((packages, before), (desk, changes[desk]['sections'])):
            master[name] = {'sections': sections, 'ancestorSections': sections,
                            'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
        attach_milestones(changes, local, master)
        independent = changes['unf-01-odata-contract']['milestones'][0]
        self.assertEqual(independent['state'], 'ready')
        self.assertNotIn('versionWait', independent)

    def test_unf_after_follows_task_moved_between_milestones(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        for moved_in_master in (True, False):
            for rule_in_destination in (True, False):
                with self.subTest(published_move=moved_in_master, destination=rule_in_destination):
                    changes, local = unf_without_progress()
                    ancestor = copy.deepcopy(local)
                    published = copy.deepcopy(local)
                    moved = published if moved_in_master else local
                    moved[desk]['parts']['1']['tasks'] = ['1.2', '1.3', '1.4']
                    moved[desk]['parts']['2']['tasks'] = ['1.1', '2.']
                    local[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['1.1']})
                    part = '2' if rule_in_destination else '1'
                    rule = {'ref': packages, 'tasks': ['1.1']}
                    if rule_in_destination:
                        rule['for'] = ['1.1']
                    published[desk]['parts'][part]['after'].append(rule)

                    master = published_archives('unf-10-apply-refresh')
                    for name in (packages, desk):
                        sections = copy.deepcopy(changes[name]['sections'])
                        master[name] = {'sections': sections, 'ancestorSections': sections,
                                        'ancestorConfig': ancestor[name], 'publishedConfig': published[name]}
                    attach_milestones(changes, local, master)
                    independent = changes['unf-01-odata-contract']['milestones'][0]
                    if rule_in_destination:
                        self.assertEqual(independent['state'], 'waiting')
                        self.assertIn(f'{packages}:1.1', independent['versionWait'])
                        self.assertIn(f'{desk}:1.1', independent['versionWait'])
                    else:
                        self.assertEqual(independent['state'], 'ready')
                        self.assertNotIn('versionWait', independent)

    def test_unf_cycle_check_keeps_local_placement_of_replanned_task(self):
        changes, definitions = unf_without_progress()
        profile, desk, schedule = 'unf-03-construction-profile', 'unf-14-operator-desk', 'unf-11-schedule'
        published = copy.deepcopy(changes)
        old_task = next(t for t in tasks(published, profile) if t['n'] == '1.3')
        self.assertEqual(old_task['vertex'], f'{profile}#accept-1')
        old_task['vertex'] = f'{profile}#1'
        original_desk = copy.deepcopy(published[desk]['sections'])
        graph = next(s['vertices'] for s in published[desk]['sections'] if s.get('vertices'))
        next(deps for node, deps in graph if node == f'{desk}#1').append(f'{schedule}#1')
        master = published_archives('unf-10-apply-refresh')
        old_sections = published[profile]['sections']
        master[profile] = {'ancestorSections': old_sections, 'sections': old_sections}
        master[desk] = {'ancestorSections': original_desk, 'sections': published[desk]['sections']}
        attach_milestones(changes, definitions, master)
        first = changes['unf-01-odata-contract']['milestones'][0]
        self.assertEqual(first['state'], 'ready')
        self.assertNotIn('versionWait', first)
        self.assertEqual(changes[desk]['milestones'][0]['state'], 'waiting')

    def test_unf_stale_roadmap_waits_for_new_required_config(self):
        changes, definitions = unf_without_progress()
        desk = 'unf-14-operator-desk'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, desk, '1', 'accept-1')
        local = definitions[desk]
        published = copy.deepcopy(local)
        master[desk].update(ancestorConfig=copy.deepcopy(local), publishedConfig=published)
        published['parts']['2']['note'] = 'Текст, не меняющий условий'

        def ready():
            attach_milestones(changes, definitions, master)
            return changes[desk]['milestones'][1]['startable']

        self.assertEqual(ready(), ['2.11', '2.12'])
        published['parts']['2']['after'] = [{'ref': 'unf-11-schedule', 'for': ['2.11', '2.12']}]
        self.assertEqual(ready(), [])
        self.assertEqual(changes[desk]['milestones'][1]['configWait'], ['2.11', '2.12'])
        local['parts']['2']['after'] = published['parts']['2']['after']
        self.assertEqual(ready(), [])
        master.update(published_archives('unf-11-schedule'))
        self.assertEqual(ready(), ['2.11', '2.12'])

    def test_unf_regrouped_after_does_not_block_confirmed_dependencies(self):
        schedule, history = 'unf-11-schedule', 'unf-12-history'
        numbers = ['1.1', '1.2', '1.3', '1.4']
        forms = ([['1.']], [numbers], [[n] for n in numbers], [['1.1', '1.2'], ['1.2', '1.3', '1.4']])

        def rules(groups):
            return [{'ref': history, 'tasks': group, 'for': ['2.17']} for group in groups]

        changes, local = unf_without_progress()
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, schedule, '1', 'accept-1', '2A', '2B', '2C')
        confirm_steps(changes, master, history, '1', 'accept-1')
        for name in (schedule, history):
            sections = copy.deepcopy(changes[name]['sections'])
            master[name].update(sections=sections, ancestorSections=changes[name]['sections'])
        base = copy.deepcopy(local[schedule])
        for previous in forms:
            for current in forms:
                with self.subTest(previous=previous, current=current):
                    local[schedule] = copy.deepcopy(base)
                    local[schedule]['after'].extend(rules(previous))
                    published = copy.deepcopy(base)
                    published['after'].extend(rules(current))
                    master[schedule].update(ancestorConfig=local[schedule], publishedConfig=published)
                    attach_milestones(changes, local, master)
                    phase = changes[schedule]['milestones'][1]
                    self.assertIsNone(phase.get('configWait'))
                    self.assertEqual(phase['startable'], ['2.17', '2.18'])

        # Новый номер в master расширяет префикс, но не фиксированный список.
        local[schedule] = copy.deepcopy(base)
        local[schedule]['after'].extend(rules([numbers]))
        published = copy.deepcopy(base)
        published['after'].append({'ref': 'unf-12', 'tasks': ['1.', '1.'], 'for': ['2.17']})
        master[schedule].update(ancestorConfig=local[schedule], publishedConfig=published)
        attach_milestones(changes, local, master)
        self.assertEqual(changes[schedule]['milestones'][1]['startable'], ['2.17', '2.18'])
        first = next(s for s in master[history]['sections'] if any(t['n'] == '1.1' for t in s['items']))
        first['items'].append({'n': '1.5', 'vertex': f'{history}#1', 'done': False})
        attach_milestones(changes, local, master)
        phase = changes[schedule]['milestones'][1]
        self.assertEqual(phase['configWait'], ['2.17'])
        self.assertEqual(phase['startable'], ['2.18'])

    def test_unf_regrouping_in_master_preserves_locally_removed_dependencies(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        ancestor = copy.deepcopy(local[desk])
        published = copy.deepcopy(ancestor)
        numbers = ['1.1', '1.2', '1.3', '1.4']
        ancestor['after'].append({'ref': packages, 'tasks': numbers, 'for': ['1.1']})
        for number in numbers:
            published['after'].append({'ref': packages, 'tasks': [number], 'for': ['1.1']})
        local[desk]['after'].append({'ref': packages, 'tasks': ['1.1'], 'for': ['1.1']})
        local[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['1.2']})
        master = published_archives('unf-10-apply-refresh')
        master[desk] = {'ancestorConfig': ancestor, 'publishedConfig': published}
        attach_milestones(changes, local, master)
        self.assertIsNone(changes[desk]['milestones'][0].get('configWait'))
        independent = changes['unf-01-odata-contract']['milestones'][0]
        self.assertEqual(independent['state'], 'ready')
        self.assertNotIn('versionWait', independent)

    def test_unf_clean_json_merge_keeps_dependency_added_in_another_rule(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        base = {name: definitions[name] for name in (packages, desk)}
        base[desk]['after'].extend([
            {'ref': packages, 'tasks': ['1.1', '1.2'], 'for': ['1.1']},
            {'ref': 'unf-11-schedule', 'tasks': ['1.1'], 'for': ['1.2']},
            {'ref': packages, 'tasks': ['1.4'], 'for': ['1.1']},
        ])
        local = copy.deepcopy(base)
        local[desk]['after'][-3]['tasks'] = ['1.1']
        local[packages]['after'].append({'ref': desk, 'tasks': ['1.1'], 'for': ['1.2']})

        def config_text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2) + '\n'

        for regroup in (False, True):
            with self.subTest(regroup=regroup):
                published = copy.deepcopy(base)
                if regroup:
                    published[desk]['after'][-3]['tasks'] = ['1.1']
                published[desk]['after'][-1]['tasks'] = ['1.2', '1.4']
                master, wait = config_evidence(changes, config_text(local), config_text(base), config_text(published))
                self.assertIsNone(wait)
                self.assertEqual(master[packages]['mergedConfig'], local[packages])
                self.assertEqual(master[desk]['mergedConfig']['after'][-3]['tasks'], ['1.1'])
                self.assertEqual(master[desk]['mergedConfig']['after'][-1]['tasks'], ['1.2', '1.4'])
                master.update(published_archives('unf-10-apply-refresh'))
                master[packages]['tasks'] = {(f'{packages}#1', '1.1'), (f'{packages}#1', '1.4')}
                attach_milestones(changes, definitions | local, master)
                part = changes[desk]['milestones'][0]
                self.assertEqual(part['startable'], [])
                self.assertIn(f'{desk}:1.1', part['versionWait'])
                self.assertIn(f'{packages}:1.2', part['versionWait'])

                # Без обратного ребра ждать должна только задача с новым условием.
                master[packages]['mergedConfig'] = base[packages]
                attach_milestones(changes, definitions | {desk: local[desk]}, master)
                part = changes[desk]['milestones'][0]
                self.assertNotIn('versionWait', part)
                self.assertEqual(part['configWait'], ['1.1'])
                self.assertEqual(part['startable'], ['1.4'])

        # Тот же JSON в одну строку даёт текстовый конфликт. Сохраняем сравнение по рёбрам.
        published = copy.deepcopy(base)
        published[desk]['after'][-3]['tasks'] = ['1.1']
        published[desk]['after'][-1]['tasks'] = ['1.2', '1.4']
        master, wait = config_evidence(changes, json.dumps({'changes': local}), config_text(base), config_text(published))
        self.assertIsNone(wait)
        self.assertNotIn('mergedConfig', master[desk])
        master.update(published_archives('unf-10-apply-refresh'))
        attach_milestones(changes, definitions | local, master)
        self.assertNotIn('versionWait', changes[desk]['milestones'][0])

    def test_unf_clean_merge_rejects_two_milestones_for_one_task(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        base = copy.deepcopy(definitions[desk])
        base['parts']['1']['tasks'] = ['1.2', '1.3', '1.4']
        base['parts']['2']['tasks'] = ['2.']
        local = copy.deepcopy(base)
        local['parts']['1']['tasks'].append('1.1')

        def text(config):
            return json.dumps({'changes': {desk: config}}, ensure_ascii=False, indent=2)

        for selector in ('1.1', '0.1'):
            with self.subTest(selector=selector):
                published = copy.deepcopy(base)
                published['parts']['2']['tasks'].append(selector)
                master, wait = config_evidence(changes, text(local), text(base), text(published))
                self.assertIsNone(wait)
                merged = master[desk]['mergedConfig']
                self.assertIn('1.1', merged['parts']['1']['tasks'])
                self.assertIn(selector, merged['parts']['2']['tasks'])
                master.update(published_archives('unf-10-apply-refresh'))
                sections = changes[desk]['sections']
                master[desk].update(sections=sections, ancestorSections=sections, mergedSections=sections)
                attach_milestones(changes, definitions | {desk: local}, master)
                first = changes[desk]['milestones'][0]
                if selector == '1.1':
                    self.assertFalse(any(part['startable'] for change in changes.values()
                                         for part in change.get('milestones', [])))
                    self.assertIn(f'{desk}:1.1', first['versionWait'])
                    self.assertIn('1 и 2', first['versionWait'])
                    self.assertEqual(first['versionWait'], changes[desk]['completionWait'])
                    with self.assertRaisesRegex(ValueError, 'назначена нескольким PR'):
                        attach_milestones(copy.deepcopy(changes), definitions | {desk: merged})
                else:
                    self.assertIn('1.1', first['startable'])
                    attach_milestones(copy.deepcopy(changes), definitions | {desk: merged})

    def test_unf_clean_merge_checks_implicit_assignment_after_checklist_move(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        path = HERE.parents[1] / changes[desk]['path'] / 'tasks.md'
        checklist = path.read_text(encoding='utf-8')
        item = '- [ ] 1.5 Проверить совместимость.\n'
        _, before = parse_tasks(checklist.replace('- [ ] 1.4 ', item + '- [ ] 1.4 ', 1), desk)
        _, moved = parse_tasks(checklist.replace('- [ ] 2.11 ', item + '- [ ] 2.11 ', 1), desk)
        changes[desk]['sections'] = before
        base = copy.deepcopy(definitions[desk])
        base['parts']['1']['tasks'] = ['1.1', '1.2', '1.3', '1.4']
        base['parts']['2']['tasks'] = ['2.']
        local = copy.deepcopy(base)
        del local['parts']['1']['tasks']
        published = copy.deepcopy(base)
        published['parts']['2']['tasks'].append('1.5')

        def text(config):
            return json.dumps({'changes': {desk: config}}, ensure_ascii=False, indent=2)

        master, wait = config_evidence(changes, text(local), text(base), text(published))
        self.assertIsNone(wait)
        self.assertIn('mergedConfig', master[desk])
        master.update(published_archives('unf-10-apply-refresh'))
        master[desk].update(sections=before, ancestorSections=before, mergedSections=before)
        attach_milestones(changes, definitions | {desk: local}, master)
        self.assertIn(f'{desk}:1.5', changes[desk]['completionWait'])

        # В итоговом Markdown строка уже не входит в первый раздел.
        master[desk].update(sections=moved, mergedSections=moved, obsoleteTasks={(f'{desk}#1', '1.5')})
        attach_milestones(changes, definitions | {desk: local}, master)
        self.assertIn('1.1', changes[desk]['milestones'][0]['startable'])
        self.assertNotIn('1.5', changes[desk]['milestones'][0]['startable'])
        self.assertEqual(changes['unf-01-odata-contract']['milestones'][0]['state'], 'ready')

    def test_unf_merged_assignment_distinguishes_local_removal_from_new_published_task(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        path = HERE.parents[1] / changes[desk]['path'] / 'tasks.md'
        checklist = path.read_text(encoding='utf-8')
        item = '- [ ] 2.50 Проверить совместимость.\n'
        _, published = parse_tasks(checklist.replace('- [ ] 1.4 ', item + '- [ ] 1.4 ', 1), desk)
        base = copy.deepcopy(definitions[desk])
        base['parts']['1']['tasks'] = ['1.']
        local = copy.deepcopy(base)
        del local['parts']['1']['tasks']
        upstream = copy.deepcopy(base)
        upstream['parts']['2']['tasks'] = ['2.']

        def text(config):
            return json.dumps({'changes': {desk: config}}, ensure_ascii=False, indent=2)

        for config in (base, upstream):
            master, wait = config_evidence(changes, text(local), text(base), text(config))
            self.assertIsNone(wait)
            master.update(published_archives('unf-10-apply-refresh'))
            master[desk].update(sections=published, ancestorSections=published, mergedSections=changes[desk]['sections'])
            attach_milestones(changes, definitions | {desk: local}, master)
            self.assertEqual(changes['unf-01-odata-contract']['milestones'][0]['state'], 'ready')

            # Без этой строки у предка она является новой задачей в master.
            master[desk]['ancestorSections'] = changes[desk]['sections']
            master[desk]['mergedSections'] = published
            attach_milestones(changes, definitions | {desk: local}, master)
            notice = changes[desk]['completionWait']
            if config == upstream:
                self.assertIn(f'{desk}:2.50', notice)
            else:
                self.assertNotIn('нескольким PR', notice or '')

    def test_unf_clean_checklist_merge_uses_the_resulting_heading(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        checklist = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        base = copy.deepcopy(definitions[desk])
        base['parts']['1']['tasks'] = ['1.1', '1.2', '1.3', '1.4']
        base['parts']['2']['tasks'] = ['2.']
        local, published = copy.deepcopy(base), copy.deepcopy(base)
        del local['parts']['1']['tasks']
        published['parts']['2']['tasks'].append('1.5')

        def text(config):
            return json.dumps({'changes': {desk: config}}, ensure_ascii=False, indent=2)

        with_heading = checklist.replace('### Приёмка вехи 1', '## Совместимость\n\n### Приёмка вехи 1', 1)
        for old, working, duplicate in ((with_heading, checklist, True), (checklist, with_heading, False)):
            with self.subTest(duplicate=duplicate):
                current = old.replace('## 2. ', '- [ ] 1.5 Проверить совместимость.\n\n## 2. ', 1)
                changes[desk]['sections'] = parse_tasks(working, desk)[1]
                evidence, wait = config_evidence(changes, text(local), text(base), text(published),
                                                 (desk, working, old, current))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                merged = evidence[desk]['mergedSections']
                self.assertEqual('1. PR 1.' in next(s['title'] for s in merged
                                 if any(t['n'] == '1.5' for t in s['items'])), duplicate)
                attach_milestones(changes, definitions | {desk: local}, evidence)
                first = changes[desk]['milestones'][0]
                if duplicate:
                    self.assertIn(f'{desk}:1.5', changes[desk]['completionWait'])
                    self.assertEqual(first['startable'], [])
                else:
                    self.assertNotIn('нескольким PR', changes[desk]['completionWait'] or '')
                    self.assertIn('1.1', first['startable'])

    def test_unf_clean_checklist_merge_keeps_task_moved_in_one_branch(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        removed = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        removed = removed.replace('- [ ] 2.11 ', '- [ ] 8.6 Дополнительная проверка.\n- [ ] 2.11 ', 1)
        task = '- [ ] 8.5 Проверить совместимость.\n'
        old = removed.replace('- [ ] 1.4 ', task + '- [ ] 1.4 ', 1)
        moved = removed.replace('- [ ] 1.1 ', task + '- [ ] 1.1 ', 1)
        base = copy.deepcopy(definitions[desk])
        base['parts']['1']['tasks'] = ['1.1', '1.2', '1.3', '1.4']
        base['parts']['2']['tasks'] = ['2.']
        remove_config, move_config = copy.deepcopy(base), copy.deepcopy(base)
        remove_config['parts']['2']['tasks'].append('8.')
        del move_config['parts']['1']['tasks']

        def text(config):
            return json.dumps({'changes': {desk: config}}, ensure_ascii=False, indent=2)

        for working, current, local, published in ((removed, moved, remove_config, move_config),
                                                   (moved, removed, move_config, remove_config)):
            with self.subTest(local_removal=working == removed):
                changes[desk]['sections'] = parse_tasks(working, desk)[1]
                evidence, wait = config_evidence(changes, text(local), text(base), text(published),
                                                 (desk, working, old, current))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                merged = evidence[desk]['mergedSections']
                self.assertEqual(sum(t['n'] == '8.5' for s in merged for t in s['items']), 1)
                attach_milestones(changes, definitions | {desk: local}, evidence)
                self.assertIn(f'{desk}:8.5', changes[desk]['completionWait'])
                self.assertFalse(any(part['startable'] for change in changes.values()
                                     for part in change.get('milestones', [])))

    def test_unf_clean_checklist_merge_rejects_same_number_added_under_two_headings(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        working = old.replace('- [ ] 1.1 ', '- [ ] 8.5 Проверка макетов.\n- [ ] 1.1 ', 1)
        current = old.replace('- [ ] 2.17 ', '- [ ] 8.5 Проверка истории.\n- [ ] 2.17 ', 1)
        changes[desk]['sections'] = parse_tasks(working, desk)[1]
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        evidence, wait = config_evidence(changes, config, config, config, (desk, working, old, current))
        self.assertIsNone(wait)
        evidence.update(published_archives('unf-10-apply-refresh'))
        attach_milestones(changes, definitions, evidence)
        notice = changes[desk]['completionWait']
        self.assertIn(f'{desk}:8.5', notice)
        self.assertIn('вехи 1 и 2', notice)

    def test_unf_clean_checklist_merge_rejects_selector_for_removed_task(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        removed = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = removed.replace('- [ ] 1.4 ', '- [ ] 8.5 Дополнительная проверка.\n- [ ] 1.4 ', 1)
        base = copy.deepcopy(definitions)
        base[desk]['parts']['1']['tasks'] = ['1.1', '1.2', '1.3', '1.4']
        selected = copy.deepcopy(base)
        selected[desk]['parts']['1']['tasks'].append('8.5')

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for working, current, local, published in ((old, removed, selected, base), (removed, old, base, selected)):
            with self.subTest(local_removal=working == removed):
                changes[desk]['sections'] = parse_tasks(working, desk)[1]
                evidence, wait = config_evidence(changes, text(local), text(base), text(published),
                                                 (desk, working, old, current))
                self.assertIsNone(wait)
                attach_milestones(changes, local, evidence)
                self.assertIn(f"{desk}, веха 1: не найдены задачи по условию '8.5'", changes[desk]['completionWait'])
                self.assertFalse(any(part['startable'] for change in changes.values()
                                     for part in change.get('milestones', [])))

    def test_unf_clean_checklist_merge_checks_cycles_in_the_resulting_pr_step(self):
        desk, packages = 'unf-14-operator-desk', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        original = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        original = original.replace('- [ ] 2.11 ', '- [ ] 2.10 Дополнительная проверка.\n- [ ] 2.11 ', 1)
        heading = '### PR 2B. Выбор на нескольких страницах и продолжение\n\n'
        moved = original.replace(heading, '', 1).replace('- [ ] 2.11 ', heading + '- [ ] 2.11 ', 1)
        local, published = copy.deepcopy(definitions), copy.deepcopy(definitions)
        local[packages]['after'].append({'ref': desk, 'tasks': ['2.13'], 'for': ['1.1']})
        published[desk]['after'].append({'ref': packages, 'tasks': ['1.1'], 'for': ['2.19']})

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for old, working, step in ((original, moved, '2B'), (moved, original, '2A')):
            with self.subTest(merged_step=step):
                current = old.replace('- [ ] 2.12 ', '- [ ] 2.19 Проверить вход.\n- [ ] 2.12 ', 1)
                changes[desk]['sections'] = parse_tasks(working, desk)[1]
                evidence, wait = config_evidence(changes, text(local), text(definitions), text(published),
                                                 (desk, working, old, current))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                merged = evidence[desk]['mergedSections']
                task = next(t for s in merged for t in s['items'] if t['n'] == '2.19')
                self.assertEqual(task['vertex'], f'{desk}#{step}')
                attach_milestones(changes, local, evidence)
                first = changes[desk]['milestones'][0]
                if step == '2A':
                    self.assertEqual(first['startable'], [])
                    self.assertIn(f'{desk}:2.19', first['versionWait'])
                    self.assertIn(f'{packages}:1.1', first['versionWait'])
                else:
                    self.assertIn('1.1', first['startable'])
                    self.assertNotIn('versionWait', first)

    def test_unf_clean_checklist_merge_detects_removed_task_in_after(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        removed = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = removed.replace('- [ ] 1.4 ', '- [ ] 8.5 Дополнительная проверка.\n- [ ] 1.4 ', 1)

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for field, part in (('for', None), ('for', '1'), ('tasks', None)):
            for local_removal in (False, True):
                with self.subTest(field=field, part=part, local_removal=local_removal):
                    with_rule = copy.deepcopy(definitions)
                    scope = with_rule[desk] if part is None else with_rule[desk]['parts'][part]
                    rule = {'ref': 'unf-13-packages', 'tasks': ['1.1'], 'for': ['1.1']}
                    if field == 'tasks':
                        rule['ref'] = desk
                    rule[field] = ['8.5']
                    scope['after'].append(rule)
                    working, current = (removed, old) if local_removal else (old, removed)
                    local, published = (definitions, with_rule) if local_removal else (with_rule, definitions)
                    changes[desk]['sections'] = parse_tasks(working, desk)[1]
                    evidence, wait = config_evidence(changes, text(local), text(definitions), text(published),
                                                     (desk, working, old, current))
                    self.assertIsNone(wait)
                    attach_milestones(changes, local, evidence)
                    notice = changes[desk]['completionWait'] or ''
                    if field == 'tasks' and local_removal:
                        self.assertNotIn('after.tasks', notice)
                    else:
                        self.assertIn(f"after.{field} '8.5'", notice)
                        self.assertFalse(any(part['startable'] for change in changes.values()
                                             for part in change.get('milestones', [])))

    def test_unf_clean_checklist_merge_drops_removed_pr_step_from_cycle_check(self):
        desk, packages = 'unf-14-operator-desk', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        raw = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = raw.replace(f'| `{desk}#2D` | `{desk}#2B`, `unf-12-history` |',
                          f'| `{desk}#2D` | `{desk}#2B`, `unf-12-history`, `{packages}` |', 1)
        joined = combine_desk_steps(old)
        noted, narrowed = copy.deepcopy(definitions), copy.deepcopy(definitions)
        noted[desk]['parts']['1']['note'] += ' Уточнить на ревью.'
        narrowed[packages]['after'].append({'ref': desk, 'for': ['2.1']})

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for working, current, local, published in ((old, joined, noted, narrowed),
                                                   (joined, old, narrowed, noted)):
            with self.subTest(local_removed_step=working == joined):
                changes[desk]['sections'] = parse_tasks(working, desk)[1]
                evidence, wait = config_evidence(changes, text(local), text(definitions), text(published),
                                                 (desk, working, old, current))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(changes, local, evidence)
                first = changes[desk]['milestones'][0]
                self.assertIn('1.1', first['startable'])
                self.assertNotIn('versionWait', first)

    def test_unf_clean_checklist_merge_validates_links_to_pr_steps(self):
        desk, packages = 'unf-14-operator-desk', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        foreign = (HERE.parents[1] / changes[packages]['path'] / 'tasks.md').read_text(encoding='utf-8')
        joined = combine_desk_steps(old)
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for step in ('2D', '2C'):
            linked = foreign.replace(f'| `{packages}#1` | `{packages}#start` |',
                                     f'| `{packages}#1` | `{packages}#start`, `{desk}#{step}` |', 1)
            for local_removed in (False, True):
                with self.subTest(step=step, local_removed=local_removed):
                    working, current = (joined, old) if local_removed else (old, joined)
                    own_foreign, master_foreign = (foreign, linked) if local_removed else (linked, foreign)
                    changes[desk]['sections'] = parse_tasks(working, desk)[1]
                    changes[packages]['sections'] = parse_tasks(own_foreign, packages)[1]
                    evidence, wait = config_evidence(changes, config, config, config,
                        (desk, working, old, current), (packages, own_foreign, foreign, master_foreign))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    attach_milestones(changes, definitions, evidence)
                    if step == '2D':
                        self.assertIn(f'Неизвестный предшественник {packages}#1: {desk}#2D',
                                      changes[desk]['completionWait'])
                        self.assertFalse(any(part['startable'] for change in changes.values()
                                             for part in change.get('milestones', [])))
                    else:
                        first = changes[desk]['milestones'][0]
                        self.assertIn('1.1', first['startable'])
                        self.assertNotIn('versionWait', first)

    def test_unf_clean_checklist_merge_validates_after_ref_to_milestone(self):
        desk, packages = 'unf-14-operator-desk', 'unf-13-packages'
        changes, base = unf_without_progress()
        root = HERE.parents[1]
        desk_tasks = (root / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = (root / changes[packages]['path'] / 'tasks.md').read_text(encoding='utf-8')
        joined = old.replace('## 3. Подтверждение и применение пакета',
                             'Подтверждение и применение пакета', 1)
        self.assertNotEqual(old, joined)
        linked_desk = desk_tasks.replace(f'| `{desk}#1` | `{desk}#start` |',
                                         f'| `{desk}#1` | `{desk}#start`, `{packages}#accept-3` |', 1)
        self.assertNotEqual(desk_tasks, linked_desk)

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for scope in ('change', 'milestone'):
            linked = copy.deepcopy(base)
            owner = linked[desk] if scope == 'change' else linked[desk]['parts']['1']
            owner['after'].append({'ref': f'{packages}#3', 'for': ['1.1']})
            for target in ('removed', 'empty', 'conflict'):
                edited = copy.deepcopy(base)
                if target == 'empty':
                    edited[packages]['parts']['3']['tasks'] = []
                    revised = old
                else:
                    del edited[packages]['parts']['3']
                    revised = joined
                retained = (old.replace('## 3. Подтверждение и применение пакета',
                                        '## 3. Применение пакета', 1)
                            if target == 'conflict' else old)
                for local_edit in (False, True):
                    with self.subTest(scope=scope, target=target, local_edit=local_edit):
                        local, published = (edited, linked) if local_edit else (linked, edited)
                        working, current = (revised, retained) if local_edit else (retained, revised)
                        own_desk, master_desk = (desk_tasks, linked_desk) if local_edit else (linked_desk, desk_tasks)
                        changes[desk]['sections'] = parse_tasks(own_desk, desk)[1]
                        changes[packages]['sections'] = parse_tasks(working, packages)[1]
                        evidence, wait = config_evidence(changes, text(local), text(base), text(published),
                            (packages, working, old, current), (desk, own_desk, desk_tasks, master_desk))
                        self.assertIsNone(wait)
                        self.assertEqual('mergedSections' in evidence[packages], target != 'conflict')
                        evidence.update(published_archives('unf-10-apply-refresh'))
                        attach_milestones(changes, local, evidence)
                        notice = changes[desk]['completionWait'] or ''
                        if target == 'removed':
                            self.assertIn(f'Неизвестная веха {packages}#3', notice)
                            self.assertIn(desk, notice)
                            self.assertFalse(any(part['startable'] for change in changes.values()
                                                 for part in change.get('milestones', [])))
                        else:
                            self.assertNotIn('Неизвестная веха', notice)
                            self.assertTrue(changes['unf-01-odata-contract']['milestones'][0]['startable'])

    def test_unf_published_change_missing_from_worktree_is_a_known_prerequisite(self):
        desk, added = 'unf-14-operator-desk', 'unf-15-example'
        changes, base = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        published = base | {added: {'parts': {'1': {'title': 'Первый шаг'}}}}

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for target, archived, marked, complete, ready in (
            (added, False, False, False, False),
            (f'{added}#1', False, False, False, False),
            (f'{added}#1', False, False, True, True),
            (added, True, False, True, False),
            (added, True, True, True, True),
        ):
            with self.subTest(target=target, archived=archived, marked=marked, complete=complete):
                current = old.replace(f'| `{desk}#1` | `{desk}#start` |',
                                      f'| `{desk}#1` | `{desk}#start`, `{target}` |', 1)
                evidence, wait = config_evidence(changes, text(base), text(base), text(published),
                    (desk, old, old, current), (added, None, None, example_change(added, done=complete)),
                    archived=(added,) if archived else ())
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                evidence[added]['epicDone'] = marked
                attach_milestones(changes, base, evidence)
                self.assertNotIn(added, changes)
                first = changes[desk]['milestones'][0]
                self.assertEqual('1.1' in first['startable'], ready)
                if not ready:
                    self.assertIn(target, first['publishedWait']['1.1'])
                self.assertNotIn('versionWait', first)
                self.assertTrue(changes['unf-13-packages']['milestones'][0]['startable'])

    def test_unf_partially_updated_worktree_resolves_published_only_target(self):
        desk, added = 'unf-14-operator-desk', 'unf-15-example'
        changes, base = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        new_config = {'parts': {'1': {'title': 'Первый шаг'}}}

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for kind in ('pr-step', 'pr-archive', 'after', 'after-phase', 'after-tasks'):
            with self.subTest(kind=kind):
                local = copy.deepcopy(base)
                current = old
                if kind.startswith('pr'):
                    ref = f'{added}#1' if kind == 'pr-step' else added
                    current = old.replace(f'| `{desk}#1` | `{desk}#start` |',
                                          f'| `{desk}#1` | `{desk}#start`, `{ref}` |', 1)
                else:
                    local[added] = new_config
                    rule = {'ref': f'{added}#1' if kind == 'after-phase' else added, 'for': ['1.1']}
                    if kind == 'after-tasks':
                        rule['tasks'] = ['1.1']
                    local[desk]['parts']['1']['after'].append(rule)
                published = local | {added: new_config}
                changes[desk]['sections'] = parse_tasks(current, desk)[1]
                evidence, wait = config_evidence(changes, text(local), text(base), text(published),
                    (desk, current, old, current), (added, None, None, example_change(added)))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(changes, local, evidence)
                first = changes[desk]['milestones'][0]
                self.assertNotIn('1.1', first['startable'])
                self.assertNotIn('versionWait', first)
                self.assertNotIn(added, changes)
                self.assertTrue(changes['unf-13-packages']['milestones'][0]['startable'])
                if kind.startswith('pr'):
                    self.assertIn(ref, first['publishedWait']['1.1'])
                else:
                    condition = next(item for item in first['conditions'] if item['change'] == added)
                    self.assertEqual(condition['source'], f'openspec/changes/{added}/tasks.md')
                    self.assertIsNone(condition['target'])
                    self.assertFalse(condition['done'])
                evidence[added]['tasks'] = {(f'{added}#1', '1.1')}
                for section in evidence[added]['sections']:
                    for task in section['items']:
                        task['done'] = True
                if kind in ('pr-archive', 'after'):
                    evidence[added].update(published_archives(added)[added])
                attach_milestones(changes, local, evidence)
                self.assertIn('1.1', changes[desk]['milestones'][0]['startable'])

    def test_unf_partially_updated_worktree_resolves_published_step_and_milestone(self):
        desk, target = 'unf-14-operator-desk', 'unf-15-example'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = example_change(target, done=True)
        title, sections = parse_tasks(old, target)
        target_change = {'title': title, 'sections': sections, 'archived': False,
                         'path': f'openspec/changes/{target}'}
        base = definitions | {target: {'parts': {'1': {'title': 'Первый шаг'}}}}

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for kind in ('step', 'change-after', 'milestone-after'):
            for done in (False, True):
                with self.subTest(kind=kind, done=done):
                    plan = copy.deepcopy(changes)
                    plan[target] = copy.deepcopy(target_change)
                    local = copy.deepcopy(base)
                    current = desk_text
                    if kind == 'step':
                        current = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
                                                  f'| `{desk}#1` | `{desk}#start`, `{target}#2` |', 1)
                        self.assertNotEqual(current, desk_text)
                    else:
                        owner = local[desk] if kind == 'change-after' else local[desk]['parts']['1']
                        owner['after'].append({'ref': f'{target}#2', 'for': ['1.1']})
                    check = 'x' if done else ' '
                    published = (old + f'\n## 2. PR 2. Новый шаг\n\n| `{target}#2` | `{target}#1` |'
                                 f' Выполнить шаг |\n\n- [{check}] 2.1 Новый шаг.\n')
                    plan[desk]['sections'] = parse_tasks(current, desk)[1]
                    evidence, wait = config_evidence(plan, text(local), text(base), text(local),
                        (desk, current, desk_text, current), (target, old, old, published))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    attach_milestones(plan, local, evidence)
                    first = plan[desk]['milestones'][0]
                    self.assertEqual('1.1' in first['startable'], done)
                    self.assertNotIn('versionWait', first)
                    self.assertNotIn(f'{target}#2', [part['id'] for part in plan[target]['milestones']])
                    self.assertTrue(plan['unf-13-packages']['milestones'][0]['startable'])
                    if kind != 'step':
                        condition = next(item for item in first['conditions'] if item['change'] == target)
                        self.assertEqual(condition['done'], done)
                        self.assertEqual(condition['unseenTasks'], [] if done else ['2.1'])
                        self.assertIsNone(condition['target'])

    def test_unf_new_published_acceptance_checks_its_archive_prerequisite(self):
        desk, packages = 'unf-14-operator-desk', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        checklist = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for successor, earlier in (('2A', 'accept-1'), ('accept-final', 'accept-2')):
            if successor == 'accept-final':
                old = checklist.replace('- [ ] ', '- [x] ')
            else:
                old = checklist.replace('- [ ] 1.', '- [x] 1.')
            published = old.replace(f'| `{desk}#{successor}` | `{desk}#{earlier}` |',
                f'| `{desk}#accept-5` | `{desk}#{earlier}`, `{packages}` | Проверить совместимость. | — |\n'
                f'| `{desk}#{successor}` | `{desk}#accept-5` |', 1)
            published = published.replace('## 3. Верификация',
                '## 5. Дополнительная проверка\n\n### Приёмка вехи 5\n\n'
                '- [x] 5.1 Зафиксировать совместимость.\n\n## 3. Верификация', 1)
            partial = published.replace(f'| `{desk}#{successor}` | `{desk}#accept-5` |',
                                        f'| `{desk}#{successor}` | `{desk}#{earlier}` |', 1)
            for working, archived in ((old, False), (old, True), (partial, False), (partial, True)):
                with self.subTest(successor=successor, archived=archived, copied_acceptance=working == partial):
                    plan = copy.deepcopy(changes)
                    plan[desk]['sections'] = parse_tasks(working, desk)[1]
                    evidence, wait = config_evidence(plan, config, config, config, (desk, working, old, published))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh', 'unf-11-schedule', 'unf-12-history'))
                    if archived:
                        evidence.update(published_archives(packages))
                    attach_milestones(plan, definitions, evidence)
                    if successor == 'accept-final':
                        self.assertEqual(plan[desk]['completionWait'] is None, archived)
                    else:
                        second = plan[desk]['milestones'][1]
                        self.assertEqual('2.11' in second['startable'], archived)
                        if not archived:
                            self.assertIn(f'{desk}#accept-5', second['publishedWait']['2.11'])

    def test_unf_external_acceptance_checks_archive_and_published_confirmation(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, base = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = example_change(target, done=True)
        accepted = old.replace(f'| `{target}#1` | `{target}#start` | Выполнить шаг |',
            f'| `{target}#1` | `{target}#start` | Выполнить шаг |\n'
            f'| `{target}#accept-1` | `{target}#1`, `{packages}` | Принять результат |', 1)
        accepted += '\n### Приёмка вехи 1\n\n- [x] 1.2 Зафиксировать приёмку.\n'
        base[target] = {'parts': {'1': {'title': 'Первый шаг'}}}

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for kind in ('step', 'milestone', 'tasks'):
            current = desk_text
            config = copy.deepcopy(base)
            if kind == 'step':
                current = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
                                            f'| `{desk}#1` | `{desk}#start`, `{target}#accept-1` |', 1)
            elif kind == 'milestone':
                config[desk]['parts']['1']['after'].append({'ref': f'{target}#1', 'for': ['1.1']})
            else:
                config[desk]['parts']['1']['after'].append({'ref': target, 'tasks': ['1.2'], 'for': ['1.1']})
            for synced in (False, True):
                for archived, marked, confirmed in ((False, False, True), (True, False, True),
                                                    (True, True, True), (True, True, False)):
                    with self.subTest(kind=kind, synced=synced, archived=archived, marked=marked, confirmed=confirmed):
                        plan = copy.deepcopy(changes)
                        working = accepted if synced else old
                        title, sections = parse_tasks(working, target)
                        plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                        'path': f'openspec/changes/{target}'}
                        plan[desk]['sections'] = parse_tasks(current, desk)[1]
                        published = accepted if confirmed else accepted.replace('- [x] 1.2 ', '- [ ] 1.2 ')
                        evidence, wait = config_evidence(plan, text(config), text(base), text(config),
                            (target, working, old, published), (desk, current, desk_text, current))
                        self.assertIsNone(wait)
                        evidence.update(published_archives('unf-10-apply-refresh'))
                        if archived:
                            evidence[packages] = {'archived': True, 'epicDone': marked}
                        attach_milestones(plan, config, evidence)
                        first = plan[desk]['milestones'][0]
                        self.assertEqual('1.1' in first['startable'], archived and marked and confirmed)
                        self.assertTrue(plan['unf-11-schedule']['milestones'][0]['startable'])

    def test_unf_published_edge_to_own_acceptance_uses_local_checklist(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        checklist = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        prior = checklist.replace('- [ ] 1.', '- [x] 1.').replace('- [ ] 2.11 ', '- [x] 2.11 ')
        prior = prior.replace('- [ ] 2.12 ', '- [x] 2.12 ')
        next_pr = prior.replace(f'| `{desk}#2B` | `{desk}#2A` |',
                                f'| `{desk}#2B` | `{desk}#2A`, `{desk}#accept-1` |', 1)
        initial = checklist.replace('- [ ] 1.', '- [x] 1.').replace('- [x] 1.3 ', '- [ ] 1.3 ', 1)
        before_acceptance_edge = initial.replace(f'| `{desk}#2A` | `{desk}#accept-1` |',
                                                 f'| `{desk}#2A` | `{desk}#1` |', 1)

        for label, old, working, published, expected in (
            ('open local row', prior, prior.replace('## 2. ', '- [ ] 1.5 Сверить сценарий.\n\n## 2. ', 1),
             next_pr, []),
            ('closed local row', prior, prior.replace('## 2. ', '- [x] 1.5 Сверить сценарий.\n\n## 2. ', 1),
             next_pr, ['2.13', '2.14']),
            ('local acceptance mark', before_acceptance_edge,
             before_acceptance_edge.replace('- [ ] 1.3 ', '- [x] 1.3 ', 1), initial, ['2.11', '2.12']),
        ):
            with self.subTest(label=label):
                plan = copy.deepcopy(changes)
                plan[desk]['sections'] = parse_tasks(working, desk)[1]
                evidence, wait = config_evidence(plan, config, config, config, (desk, working, old, published))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(plan, definitions, evidence)
                self.assertEqual(plan[desk]['milestones'][1]['startable'], expected)
                plan[desk]['sections'] = evidence[desk]['mergedSections']
                attach_milestones(plan, definitions, evidence)
                self.assertEqual(plan[desk]['milestones'][1]['startable'], expected)

    def test_unf_published_edge_to_external_acceptance_requires_new_local_rows_in_master(self):
        desk, target = 'unf-14-operator-desk', 'unf-15-example'
        changes, definitions = unf_without_progress()
        old = example_change(target, done=True)
        old = old.replace(' | Выполнить шаг |',
            f' | Выполнить шаг |\n| `{target}#accept-1` | `{target}#1` | Принять результат |', 1)
        old += '\n### Приёмка вехи 1\n\n- [x] 1.2 Зафиксировать приёмку.\n'
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        new_desk = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
                                     f'| `{desk}#1` | `{desk}#start`, `{target}#accept-1` |', 1)
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'}}}
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for check, published in ((' ', False), ('x', False), ('x', True)):
            with self.subTest(check=check, published=published):
                working = old + f'- [{check}] 1.5 Дополнительная проверка.\n'
                plan = copy.deepcopy(changes)
                title, sections = parse_tasks(working, target)
                plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                'path': f'openspec/changes/{target}'}
                evidence, wait = config_evidence(plan, config, config, config,
                    (target, working, old, working if published else old), (desk, desk_text, desk_text, new_desk))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(plan, definitions, evidence)
                self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], published)

    def test_unf_published_acceptance_checks_nested_own_checklist(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = old.replace('- [ ] 1.', '- [x] 1.')
        published = old.replace(f'| `{desk}#2A` | `{desk}#accept-1` |',
            f'| `{desk}#accept-5` | `{desk}#accept-1` | Проверить совместимость. | — |\n'
            f'| `{desk}#2A` | `{desk}#accept-5` |', 1)
        published = published.replace('## 3. Верификация',
            '## 5. Дополнительная проверка\n\n### Приёмка вехи 5\n\n'
            '- [x] 5.1 Зафиксировать совместимость.\n\n## 3. Верификация', 1)
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for checked in (False, True):
            with self.subTest(checked=checked):
                plan = copy.deepcopy(changes)
                mark = 'x' if checked else ' '
                working = old.replace('## 2. ', f'- [{mark}] 1.5 Проверить результат.\n\n## 2. ', 1)
                plan[desk]['sections'] = parse_tasks(working, desk)[1]
                evidence, wait = config_evidence(plan, config, config, config, (desk, working, old, published))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(plan, definitions, evidence)
                self.assertEqual(plan[desk]['milestones'][1]['startable'], ['2.11', '2.12'] if checked else [])
                plan[desk]['sections'] = evidence[desk]['mergedSections']
                attach_milestones(plan, definitions, evidence)
                self.assertEqual(plan[desk]['milestones'][1]['startable'], ['2.11', '2.12'] if checked else [])

    def test_unf_nested_external_acceptance_checks_local_rows_until_they_are_published(self):
        desk, target, bridge = 'unf-14-operator-desk', 'unf-15-example', 'unf-16-bridge'
        changes, definitions = unf_without_progress()
        old_desk = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        desk_text = old_desk.replace(f'| `{desk}#1` | `{desk}#start` |',
                                    f'| `{desk}#1` | `{desk}#start`, `{bridge}#accept-1` |', 1)

        def accepted(name, extra=''):
            return (example_change(name, done=True)
                    + f'\n| `{name}#accept-1` | `{name}#1`{extra} | Принять результат |\n'
                    + '\n### Приёмка вехи 1\n\n- [x] 1.2 Зафиксировать приёмку.\n')

        old = accepted(target)
        bridge_text = accepted(bridge, f', `{target}#accept-1`')
        for name in (target, bridge):
            definitions[name] = {'parts': {'1': {'title': 'Первый шаг'}}}
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for mark, published in ((' ', False), ('x', False), (' ', True), ('x', True)):
            with self.subTest(mark=mark, published=published):
                plan = copy.deepcopy(changes)
                working = old + f'- [{mark}] 1.5 Дополнительная проверка.\n'
                for name, content in ((target, working), (bridge, bridge_text)):
                    title, sections = parse_tasks(content, name)
                    plan[name] = {'title': title, 'sections': sections, 'archived': False,
                                  'path': f'openspec/changes/{name}'}
                plan[desk]['sections'] = parse_tasks(desk_text, desk)[1]
                evidence, wait = config_evidence(plan, config, config, config,
                    (desk, desk_text, old_desk, desk_text), (target, working, old, working if published else old),
                    (bridge, bridge_text, bridge_text, bridge_text))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(plan, definitions, evidence)
                self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], published and mark == 'x')

    def test_unf_external_acceptance_reads_replacement_rows_from_master(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        desk_text = desk_old.replace(f'| `{desk}#1` | `{desk}#start` |',
                                    f'| `{desk}#1` | `{desk}#start`, `{target}#accept-1` |', 1)
        first_text = example_change(target, done=True) + (
            f'\n| `{target}#accept-1` | `{target}#1`, `{packages}` | Принять результат |\n')
        old = first_text + '\n### Приёмка вехи 1\n\n- [x] 1.2 Зафиксировать приёмку.\n'
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'}}}
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for mark in (' ', 'x'):
            for synced in (False, True):
                with self.subTest(mark=mark, synced=synced):
                    plan = copy.deepcopy(changes)
                    current = (first_text + '\n- [x] 1.2 Зафиксировать результат PR.\n'
                               f'\n### Приёмка вехи 1\n\n- [{mark}] 1.5 Проверить приёмку.\n')
                    working = current if synced else old
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    plan[desk]['sections'] = parse_tasks(desk_text, desk)[1]
                    evidence, wait = config_evidence(plan, config, config, config,
                        (desk, desk_text, desk_text, desk_text), (target, working, old, current))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh', packages))
                    attach_milestones(plan, definitions, evidence)
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], mark == 'x')

    def test_unf_external_acceptance_requires_published_rows_of_its_pr(self):
        desk, provider = 'unf-14-operator-desk', 'unf-15-example'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = (example_change(provider, done=True)
               + f'\n| `{provider}#accept-1` | `{provider}#1` | Принять результат |\n'
               + '\n### Приёмка вехи 1\n\n- [x] 1.2 Зафиксировать приёмку.\n')
        definitions[provider] = {'parts': {'1': {'title': 'Первый шаг'}}}
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for ref in ('1', 'accept-1'):
            current_desk = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
                f'| `{desk}#1` | `{desk}#start`, `{provider}#{ref}` |', 1)
            for mark, published in ((' ', False), ('x', False), (' ', True), ('x', True)):
                with self.subTest(ref=ref, mark=mark, published=published):
                    plan = copy.deepcopy(changes)
                    working = old.replace('- [x] 1.1 ', f'- [{mark}] 1.5 Проверить поставку.\n- [x] 1.1 ', 1)
                    title, sections = parse_tasks(working, provider)
                    plan[provider] = {'title': title, 'sections': sections, 'archived': False,
                                      'path': f'openspec/changes/{provider}'}
                    plan[desk]['sections'] = parse_tasks(current_desk, desk)[1]
                    evidence, wait = config_evidence(plan, config, config, config,
                        (desk, current_desk, desk_text, current_desk), (provider, working, old, working if published else old))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    attach_milestones(plan, definitions, evidence)
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], published and mark == 'x')

    def test_unf_acceptance_reads_replacement_rows_of_required_pr_from_master(self):
        desk = 'unf-14-operator-desk'
        changes, definitions = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = old.replace('- [ ] 1.', '- [x] 1.')
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for mark in (' ', 'x'):
            current = old
            for number in ('1', '2', '4'):
                current = current.replace(f'- [x] 1.{number} ', f'- [{mark}] 1.1{number} ', 1)
            for synced in (False, True):
                with self.subTest(mark=mark, synced=synced):
                    plan = copy.deepcopy(changes)
                    working = current if synced else old
                    plan[desk]['sections'] = parse_tasks(working, desk)[1]
                    evidence, wait = config_evidence(plan, config, config, config, (desk, working, old, current))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    attach_milestones(plan, definitions, evidence)
                    self.assertEqual(plan[desk]['milestones'][1]['startable'], ['2.11', '2.12'] if mark == 'x' else [])

    def test_unf_external_milestone_reads_replacement_rows_from_master(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        first_text = example_change(target, done=True) + (
            f'\n| `{target}#accept-1` | `{target}#1`, `{packages}` | Принять результат |\n')
        old = first_text + '\n### Приёмка вехи 1\n\n- [x] 1.2.1 Зафиксировать приёмку.\n'
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг', 'tasks': ['1.2.']}}}
        definitions[desk]['parts']['1']['after'].append({'ref': f'{target}#1', 'for': ['1.1']})
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for mark in (' ', 'x'):
            for synced in (False, True):
                with self.subTest(mark=mark, synced=synced):
                    plan = copy.deepcopy(changes)
                    current = (first_text + '\n- [x] 1.2.1 Зафиксировать результат PR.\n'
                               f'\n### Приёмка вехи 1\n\n- [{mark}] 1.2.2 Проверить приёмку.\n')
                    working = current if synced else old
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, config, config, config,
                        (desk, desk_text, desk_text, desk_text), (target, working, old, current))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh', packages))
                    attach_milestones(plan, definitions, evidence)
                    first = plan[desk]['milestones'][0]
                    self.assertEqual('1.1' in first['startable'], mark == 'x')
                    self.assertIn('1.4', first['startable'])

    def test_unf_external_milestone_replacement_keeps_archive_for_published_acceptance(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        definitions[target] = {'parts': {'1': {'tasks': ['1.']}}}
        definitions[desk]['parts']['1']['after'].append({'ref': f'{target}#1', 'for': ['1.1']})
        published_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        definitions[target]['parts']['1']['tasks'] = ['1.1.']
        local_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True).replace('- [x] 1.1 ', '- [x] 1.1.1 ')
        old += (f'\n| `{target}#accept-1` | `{target}#1`, `{packages}` | Принять результат |\n'
                '\n### Приёмка вехи 1\n\n- [x] 1.2 Зафиксировать приёмку.\n')
        current = old.replace('- [x] 1.1.1 ', '- [x] 1.1.2 ')
        for working in (old, current):
            for archived in (False, True):
                with self.subTest(synced=working == current, archived=archived):
                    plan = copy.deepcopy(changes)
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, local_config, published_config, published_config,
                        (desk, desk_text, desk_text, desk_text), (target, working, old, current))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    if archived:
                        evidence.update(published_archives(packages))
                    attach_milestones(plan, definitions, evidence)
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], archived)

    def test_unf_after_selectors_wait_for_archive_required_by_published_pr(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        old = example_change(target, done=True)
        provider = old.replace(f'`{target}#start` |', f'`{target}#start`, `{packages}` |', 1)
        title, sections = parse_tasks(old, target)
        changes[target] = {'title': title, 'sections': sections, 'archived': False,
                           'path': f'openspec/changes/{target}'}
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'}}}
        for after in ({'ref': f'{target}#1'}, {'ref': target, 'tasks': ['1.1']}):
            plan_config = copy.deepcopy(definitions)
            plan_config[desk]['parts']['1']['after'].append({**after, 'for': ['1.1']})
            config = json.dumps({'changes': plan_config}, ensure_ascii=False, indent=2)
            for working in (old, provider):
                for archived in (False, True):
                    with self.subTest(after=after, synced=working == provider, archived=archived):
                        plan = copy.deepcopy(changes)
                        plan[target]['sections'] = parse_tasks(working, target)[1]
                        evidence, wait = config_evidence(plan, config, config, config,
                            (desk, desk_text, desk_text, desk_text), (target, working, old, provider))
                        self.assertIsNone(wait)
                        evidence.update(published_archives('unf-10-apply-refresh'))
                        if archived:
                            evidence.update(published_archives(packages))
                        attach_milestones(plan, plan_config, evidence)
                        self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], archived)
                        self.assertEqual(plan[target]['milestones'][0]['state'], 'done' if archived else 'waiting')

    def test_unf_start_checks_change_archive_for_provider_and_consumer(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        consumer = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
            f'| `{desk}#1` | `{desk}#start`, `{target}#1` |', 1)
        provider = example_change(target, done=True)
        title, sections = parse_tasks(provider, target)
        changes[target] = {'title': title, 'sections': sections, 'archived': False,
                           'path': f'openspec/changes/{target}'}
        changes[desk]['sections'] = parse_tasks(consumer, desk)[1]
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'}}}
        ancestor = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        published_definitions = copy.deepcopy(definitions)
        published_definitions[target]['after'] = [packages]
        published = json.dumps({'changes': published_definitions}, ensure_ascii=False, indent=2)
        for synced in (False, True):
            local_defs = published_definitions if synced else definitions
            for archived, epic_done in ((False, False), (True, False), (True, True)):
                with self.subTest(synced=synced, archived=archived, epic_done=epic_done):
                    plan = copy.deepcopy(changes)
                    evidence, wait = config_evidence(plan, published if synced else ancestor, ancestor, published,
                        (desk, consumer, consumer, consumer), (target, provider, provider, provider))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                    attach_milestones(plan, local_defs, evidence)
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], epic_done)
                    self.assertEqual(plan[target]['milestones'][0]['state'], 'done' if epic_done and synced else 'waiting')

    def test_unf_sequential_prs_wait_for_start_archive(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        provider = ('# Новый change\n\n## 2. Веха\n\n### PR 2A. Первый шаг\n\n- [x] 2.1 Выполнить шаг.\n'
                    '\n### PR 2B. Второй шаг\n\n- [x] 2.2 Выполнить шаг.\n'
                    '\n### Приёмка вехи 2\n\n- [x] 2.3 Проверить результат.\n')
        title, sections = parse_tasks(provider, target)
        changes[target] = {'title': title, 'sections': sections, 'archived': False,
                           'path': f'openspec/changes/{target}'}
        definitions[target] = {'sequentialSteps': True, 'after': [packages], 'parts': {'2': {'title': 'Веха'}}}
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for step in ('2A', '2B'):
            consumer = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
                f'| `{desk}#1` | `{desk}#start`, `{target}#{step}` |', 1)
            for archived, epic_done in ((False, False), (True, False), (True, True)):
                with self.subTest(step=step, archived=archived, epic_done=epic_done):
                    plan = copy.deepcopy(changes)
                    plan[desk]['sections'] = parse_tasks(consumer, desk)[1]
                    evidence, wait = config_evidence(plan, config, config, config,
                        (desk, consumer, consumer, consumer), (target, provider, provider, provider))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                    attach_milestones(plan, definitions, evidence)
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], epic_done)
                    self.assertEqual(plan[target]['milestones'][0]['state'], 'done' if epic_done else 'waiting')

    def test_unf_archiving_waits_for_unseen_closed_pr_with_archive_dependency(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        consumer = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
            f'| `{desk}#1` | `{desk}#start`, `{target}#2` |', 1)
        changes[desk]['sections'] = parse_tasks(consumer, desk)[1]
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'}, '2': {'title': 'Дополнительный шаг'}}}
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True)
        published = old + (f'\n## 2. PR 2. Дополнительный шаг\n\n'
                           f'| `{target}#2` | `{target}#1`, `{packages}` | Сверить архив |\n'
                           '\n- [x] 2.1 Зафиксировать результат.\n')
        for working in (old, published):
            for archived, epic_done in ((False, False), (True, False), (True, True)):
                with self.subTest(synced=working == published, archived=archived, epic_done=epic_done):
                    plan = copy.deepcopy(changes)
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, config, config, config,
                        (desk, consumer, desk_text, consumer), (target, working, old, published))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                    attach_milestones(plan, definitions, evidence)
                    state = plan[target]
                    self.assertFalse(state['hasUnseenMasterTasks'])
                    may_archive = not state['completionWait'] and all(m['state'] == 'done' for m in state['milestones'])
                    self.assertEqual(may_archive, epic_done)
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], epic_done)

    def test_unf_archiving_checks_after_on_unseen_milestone(self):
        target, packages = 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'}, '2': {'title': 'Дополнительный шаг'}}}
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        published_defs = copy.deepcopy(definitions)
        published_defs[target]['parts']['2']['after'] = [{'ref': packages, 'for': ['2.1']}]
        published_config = json.dumps({'changes': published_defs}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True)
        published = old + (f'\n## 2. PR 2. Дополнительный шаг\n\n'
                           f'| `{target}#2` | `{target}#start` | Сверить архив |\n'
                           '\n- [x] 2.1 Зафиксировать результат.\n')
        for working, local_defs, local_config in ((old, definitions, old_config),
                                                  (old, published_defs, published_config),
                                                  (published, published_defs, published_config)):
            for archived, epic_done in ((False, False), (True, False), (True, True)):
                with self.subTest(synced=working == published, archive=archived, epic_done=epic_done):
                    plan = copy.deepcopy(changes)
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, local_config, old_config, published_config,
                        (target, working, old, published))
                    self.assertIsNone(wait)
                    evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                    attach_milestones(plan, local_defs, evidence)
                    state = plan[target]
                    may_archive = not state['completionWait'] and all(m['state'] == 'done' for m in state['milestones'])
                    self.assertEqual(may_archive, epic_done)

    def test_unf_partial_after_for_json_keeps_waiting_for_published_rows(self):
        target, packages = 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'}, '2': {'title': 'Дополнительный шаг'}}}
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True)
        for scope in ('change', 'milestone'):
            if scope == 'change':
                published = old + (f'\n## 2. PR 2. Дополнительный шаг\n\n'
                                   f'| `{target}#2` | `{target}#1` | Сверить архив |\n'
                                   '\n- [x] 2.1 Зафиксировать результат.\n')
                task = '2.1'
            else:
                published = old + '\n- [x] 1.2 Зафиксировать результат.\n'
                task = '1.2'
            for optional in (False, True):
                updated = copy.deepcopy(definitions)
                settings = updated[target] if scope == 'change' else updated[target]['parts']['1']
                settings['after'] = [{'ref': packages, 'for': [task], 'optional': optional}]
                new_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
                for working in (old, published):
                    for archived in (False, True):
                        with self.subTest(scope=scope, optional=optional, synced=working == published, archived=archived):
                            plan = copy.deepcopy(changes)
                            title, sections = parse_tasks(working, target)
                            plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                            'path': f'openspec/changes/{target}'}
                            evidence, wait = config_evidence(plan, new_config, old_config, new_config,
                                (target, working, old, published))
                            self.assertIsNone(wait)
                            if archived:
                                evidence.update(published_archives(packages))
                            attach_milestones(plan, updated, evidence)
                            state = plan[target]
                            if working == old:
                                expected = 'waiting' if scope == 'milestone' and not (archived or optional) else 'done'
                                self.assertEqual([m['state'] for m in state['milestones']], [expected])
                            may_archive = not state['completionWait'] and all(m['state'] == 'done'
                                                                            for m in state['milestones'])
                            self.assertEqual(may_archive, archived or optional)

    def test_unf_partial_json_selects_published_milestone_task_and_its_after(self):
        target, packages = 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг', 'tasks': ['1.1']}}}
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True)
        for selector in ('1.2.1', '1.2.'):
            updated = copy.deepcopy(definitions)
            settings = updated[target]['parts']['1']
            settings['tasks'].append(selector)
            settings['after'] = [{'ref': packages, 'for': [selector]}]
            new_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
            for checked, archived in ((False, True), (True, False), (True, True)):
                mark = 'x' if checked else ' '
                published = old + f'\n- [{mark}] 1.2.1 Сверить архив.\n'
                for working in (old, published):
                    with self.subTest(selector=selector, synced=working == published, checked=checked, archived=archived):
                        plan = copy.deepcopy(changes)
                        title, sections = parse_tasks(working, target)
                        plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                        'path': f'openspec/changes/{target}'}
                        evidence, wait = config_evidence(plan, new_config, old_config, new_config,
                            (target, working, old, published))
                        self.assertIsNone(wait)
                        if archived:
                            evidence.update(published_archives(packages))
                        attach_milestones(plan, updated, evidence)
                        state = plan[target]
                        phase = state['milestones'][0]
                        self.assertEqual(phase['tasks'], ['1.1'] if working == old else ['1.1', '1.2.1'])
                        may_archive = (not state['hasUnseenMasterTasks'] and not state['completionWait']
                                       and phase['state'] == 'done')
                        self.assertEqual(may_archive, checked and archived)

    def test_unf_milestone_with_only_published_tasks_keeps_status_and_dependency(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        definitions[desk]['parts']['1']['after'].append({'ref': f'{target}#1', 'for': ['1.1']})
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг', 'tasks': ['1.1']}}}
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True)
        for selectors in (['1.2.1'], ['1.2.'], []):
            updated = copy.deepcopy(definitions)
            updated[target]['parts']['1']['tasks'] = selectors
            new_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
            for checked, archived, epic_done in ((False, True, True), (True, False, False),
                                                 (True, True, False), (True, True, True)):
                mark = 'x' if checked else ' '
                published = old + (f'\n| `{target}#1B` | `{target}#1`, `{packages}` | Сверить архив |\n'
                                   f'\n### PR 1B. Сверка\n\n- [{mark}] 1.2.1 Проверить архив.\n')
                for working in (old, published):
                    with self.subTest(selectors=selectors, synced=working == published, checked=checked,
                                      archived=archived, epic_done=epic_done):
                        plan = copy.deepcopy(changes)
                        title, sections = parse_tasks(working, target)
                        plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                        'path': f'openspec/changes/{target}'}
                        evidence, wait = config_evidence(plan, new_config, old_config, new_config,
                            (desk, desk_text, desk_text, desk_text), (target, working, old, published))
                        self.assertIsNone(wait)
                        evidence.update(published_archives('unf-10-apply-refresh'))
                        evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                        attach_milestones(plan, updated, evidence)
                        state = plan[target]
                        phase = state['milestones'][0]
                        ready = bool(selectors) and checked and epic_done
                        self.assertEqual(phase['tasks'], ['1.2.1'] if working == published and selectors else [])
                        self.assertEqual(phase.get('publishedTasks'), ['1.2.1'] if working == old and selectors else None)
                        if not selectors:
                            expected = 'unknown'
                        elif ready:
                            expected = 'done'
                        elif working == published and not checked:
                            expected = 'ready'
                        else:
                            expected = 'waiting'
                        self.assertEqual(phase['state'], expected)
                        self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], ready)
                        may_archive = (not state['hasUnseenMasterTasks'] and not state['completionWait']
                                       and phase['state'] == 'done')
                        self.assertEqual(may_archive, ready)

    def test_unf_consumer_waits_for_archive_in_published_milestone_after(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        definitions[desk]['parts']['1']['after'].append({'ref': f'{target}#1', 'for': ['1.1']})
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг', 'tasks': ['1.1']}}}
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        updated = copy.deepcopy(definitions)
        updated[target]['parts']['1'].update(tasks=['1.2'], after=[{'ref': packages, 'for': ['1.2']}])
        new_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True)
        published = old + '\n- [x] 1.2 Проверить результат.\n'
        for working in (old, published):
            for archived, epic_done in ((False, False), (True, False), (True, True)):
                with self.subTest(synced=working == published, archived=archived, epic_done=epic_done):
                    plan = copy.deepcopy(changes)
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, new_config, old_config, new_config,
                        (desk, desk_text, desk_text, desk_text), (target, working, old, published))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                    attach_milestones(plan, updated, evidence)
                    self.assertEqual(plan[target]['milestones'][0]['state'], 'done' if epic_done else 'waiting')
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], epic_done)

    def test_unf_own_dependency_uses_local_narrowed_milestone_with_published_rows(self):
        desk, target = 'unf-14-operator-desk', 'unf-15-example'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        definitions[desk]['parts']['1']['after'].append({'ref': f'{target}#1', 'for': ['1.1']})
        first = example_change(target)
        second = (f'\n## 2. PR 2. Следующая веха\n\n| `{target}#2` | `{target}#start` | Выполнить шаг |\n'
                  '\n- [ ] 2.1 Выполнить следующий шаг.\n')
        old = first + second
        published = first + (f'\n| `{target}#1B` | `{target}#start` | Выполнить независимый шаг |\n'
                             '\n### PR 1B. Сверка\n\n- [x] 1.2 Сверить данные.\n') + second
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг'},
                                         '2': {'title': 'Следующий шаг', 'after': [f'{target}#1']}}}
        published_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        updated = copy.deepcopy(definitions)
        updated[target]['parts']['1']['tasks'] = ['1.2']
        local_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
        for working in (old, published):
            with self.subTest(synced=working == published):
                plan = copy.deepcopy(changes)
                title, sections = parse_tasks(working, target)
                plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                'path': f'openspec/changes/{target}'}
                evidence, wait = config_evidence(plan, local_config, published_config, published_config,
                    (desk, desk_text, desk_text, desk_text), (target, working, old, published))
                self.assertIsNone(wait)
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(plan, updated, evidence)
                first_phase, second_phase = plan[target]['milestones']
                self.assertEqual(first_phase['state'], 'done')
                self.assertEqual(second_phase['startable'], ['2.1'])
                self.assertNotIn('1.1', plan[desk]['milestones'][0]['startable'])

    def test_unf_published_milestone_replaces_obsolete_rows_selected_by_prefix(self):
        target = 'unf-15-example'
        changes, definitions = unf_without_progress()
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг', 'tasks': ['1.1', '1.2.0']}}}
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True) + '\n- [x] 1.2.0 Прежняя проверка.\n'
        published = old.replace('1.2.0 Прежняя', '1.2.1 Новая')
        for selector in ('1.2.1', '1.2.'):
            with self.subTest(selector=selector):
                plan, updated = copy.deepcopy(changes), copy.deepcopy(definitions)
                updated[target]['parts']['1']['tasks'] = [selector]
                config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
                title, sections = parse_tasks(old, target)
                plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                'path': f'openspec/changes/{target}'}
                evidence, wait = config_evidence(plan, config, old_config, config, (target, old, old, published))
                self.assertIsNone(wait)
                attach_milestones(plan, updated, evidence)
                phase = plan[target]['milestones'][0]
                self.assertEqual(phase.get('publishedTasks'), ['1.2.1'])
                self.assertEqual(phase['state'], 'done')
                self.assertTrue(plan[target]['hasObsoleteTasks'])

    def test_unf_published_sequential_milestone_waits_for_reopened_predecessor(self):
        target = 'unf-15-example'
        changes, definitions = unf_without_progress()
        definitions[target] = {'sequentialSteps': True, 'parts': {'1': {'title': 'Веха'}}}
        updated = copy.deepcopy(definitions)
        updated[target]['parts']['1']['tasks'] = ['1.2']
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        new_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
        old = ('# Новый change\n\n## 1. Веха\n\n### PR 1A. Первый шаг\n\n- [x] 1.1 Выполнить шаг.\n'
               '\n### Приёмка вехи 1\n\n- [x] 1.3 Принять результат.\n')
        with_step = old.replace('### Приёмка вехи 1',
                                '### PR 1B. Второй шаг\n\n- [x] 1.2 Сверить результат.\n\n### Приёмка вехи 1')
        for reopened in (False, True):
            published = with_step.replace('- [x] 1.1 ', '- [ ] 1.1 ') if reopened else with_step
            for working in (old, published):
                with self.subTest(reopened=reopened, synced=working == published):
                    plan = copy.deepcopy(changes)
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, new_config, old_config, new_config,
                        (target, working, old, published))
                    self.assertIsNone(wait)
                    attach_milestones(plan, updated, evidence)
                    phase = plan[target]['milestones'][0]
                    self.assertEqual(phase['state'], 'waiting' if reopened else 'done')
                    self.assertEqual(plan[target]['completionWait'] is None, not reopened)

    def test_unf_direct_task_dependency_checks_only_its_required_archive(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг', 'tasks': ['1.1']}}}
        old = example_change(target, done=True)
        published = old + '\n- [x] 1.2.1 Проверить результат.\n'
        for selected, optional in (('1.2.1', False), ('1.2.', False), ('1.2.1', True), ('1.1', False)):
            base = copy.deepcopy(definitions)
            base[desk]['parts']['1']['after'].append({'ref': target, 'tasks': [selected], 'for': ['1.1']})
            updated = copy.deepcopy(base)
            updated[target]['parts']['1'].update(tasks=['1.2.1'],
                after=[{'ref': packages, 'for': ['1.2.1'], 'optional': optional}])
            old_config = json.dumps({'changes': base}, ensure_ascii=False, indent=2)
            new_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
            for working in (old, published):
                for archived, epic_done in ((False, False), (True, False), (True, True)):
                    with self.subTest(selected=selected, optional=optional, synced=working == published,
                                      archived=archived, epic_done=epic_done):
                        plan = copy.deepcopy(changes)
                        title, sections = parse_tasks(working, target)
                        plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                        'path': f'openspec/changes/{target}'}
                        evidence, wait = config_evidence(plan, new_config, old_config, new_config,
                            (desk, desk_text, desk_text, desk_text), (target, working, old, published))
                        self.assertIsNone(wait)
                        evidence.update(published_archives('unf-10-apply-refresh'))
                        evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                        attach_milestones(plan, updated, evidence)
                        self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'],
                                         epic_done or optional or selected == '1.1')

    def test_unf_mixed_milestone_waits_for_prefix_of_hidden_published_task(self):
        target = 'unf-15-example'
        changes, definitions = unf_without_progress()
        definitions[target] = {'sequentialSteps': True, 'parts': {'1': {'title': 'Веха'}}}
        updated = copy.deepcopy(definitions)
        updated[target]['parts']['1']['tasks'] = ['1.1', '1.3']
        old_config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        new_config = json.dumps({'changes': updated}, ensure_ascii=False, indent=2)
        old = ('# Новый change\n\n## 1. Веха\n\n### PR 1A. Первый шаг\n\n- [x] 1.1 Выполнить шаг.\n'
               '\n### PR 1B. Второй шаг\n\n- [x] 1.2 Выполнить шаг.\n'
               '\n### Приёмка вехи 1\n\n- [x] 1.4 Принять результат.\n')
        with_step = old.replace('### Приёмка вехи 1',
                                '### PR 1C. Третий шаг\n\n- [x] 1.3 Сверить результат.\n\n### Приёмка вехи 1')
        for reopened in (False, True):
            published = with_step.replace('- [x] 1.2 ', '- [ ] 1.2 ') if reopened else with_step
            for working in (old, published):
                with self.subTest(reopened=reopened, synced=working == published):
                    plan = copy.deepcopy(changes)
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, new_config, old_config, new_config,
                        (target, working, old, published))
                    self.assertIsNone(wait)
                    attach_milestones(plan, updated, evidence)
                    state = plan[target]
                    phase = state['milestones'][0]
                    self.assertEqual(phase['tasks'], ['1.1'] if working == old else ['1.1', '1.3'])
                    self.assertEqual(phase['state'], 'waiting' if reopened else 'done')
                    self.assertEqual(state['completionWait'] is None, not reopened)

    def test_unf_archiving_checks_pr_left_in_common_checklist(self):
        target, packages = 'unf-15-example', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        definitions[target] = {'parts': {'1': {'title': 'Первый шаг', 'tasks': ['1.1']}}}
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        old = example_change(target, done=True)
        working = old + (f'\n| `{target}#1B` | `{target}#1`, `{packages}` | Сверить архив |\n'
                         '\n### PR 1B. Следующий шаг\n\n- [x] 1.2 Зафиксировать результат.\n')
        for published in (old, working):
            for archived, epic_done in ((False, False), (True, False), (True, True)):
                with self.subTest(published=published == working, archived=archived, epic_done=epic_done):
                    plan = copy.deepcopy(changes)
                    title, sections = parse_tasks(working, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, config, config, config, (target, working, old, published))
                    self.assertIsNone(wait)
                    evidence[packages] = {'archived': archived, 'epicDone': epic_done}
                    attach_milestones(plan, definitions, evidence)
                    state = plan[target]
                    self.assertEqual(state['commonTasks'], ['1.2'])
                    self.assertEqual(state['milestones'][0]['state'], 'done')
                    self.assertEqual(state['completionWait'] is None, published == working and epic_done)

    def test_unf_final_acceptance_waits_for_archive_required_by_published_pr(self):
        desk, packages = 'unf-14-operator-desk', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        original = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = original.replace('- [ ] ', '- [x] ')
        marker = f'| `{desk}#accept-2` |'
        current = old.replace(marker, f'| `{desk}#2E` | `{desk}#2D`, `{packages}` | Сверить перенос |\n' + marker, 1)
        current = current.replace(f'`{desk}#2C`, `{desk}#2D` | Пройти',
                                  f'`{desk}#2C`, `{desk}#2D`, `{desk}#2E` | Пройти', 1)
        current = current.replace('### Приёмка вехи 2',
                                  '### PR 2E. Проверка\n\n- [x] 2.19 Сверить перенос.\n\n### Приёмка вехи 2', 1)
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        for working in (old, current):
            for archived in (False, True):
                with self.subTest(synced=working == current, archived=archived):
                    plan = copy.deepcopy(changes)
                    plan[desk]['sections'] = parse_tasks(working, desk)[1]
                    evidence, wait = config_evidence(plan, config, config, config, (desk, working, old, current))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh', 'unf-11-schedule', 'unf-12-history'))
                    if archived:
                        evidence.update(published_archives(packages))
                    attach_milestones(plan, definitions, evidence)
                    self.assertEqual(plan[desk]['completionWait'] is None, archived)

    def test_unf_pr_reordering_keeps_own_acceptance_and_external_dependencies_ready(self):
        desk, packages = 'unf-14-operator-desk', 'unf-13-packages'
        changes, definitions = unf_without_progress()
        original = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        published = (original.replace('- [ ] 1.', '- [x] 1.')
                    .replace('- [ ] 2.11 ', '- [x] 2.11 ').replace('- [ ] 2.12 ', '- [x] 2.12 '))
        working = published
        for node, before, after in (('accept-1', '1', '2A'), ('2A', 'accept-1', '1'), ('2B', '2A', 'accept-1')):
            working = working.replace(f'| `{desk}#{node}` | `{desk}#{before}` |',
                                      f'| `{desk}#{node}` | `{desk}#{after}` |', 1)
        changes[desk]['sections'] = parse_tasks(working, desk)[1]
        config = json.dumps({'changes': definitions}, ensure_ascii=False, indent=2)
        packages_text = (HERE.parents[1] / changes[packages]['path'] / 'tasks.md').read_text(encoding='utf-8')
        for step in ('2A', 'accept-1'):
            for current in (published, working):
                with self.subTest(step=step, synced=current == working):
                    plan = copy.deepcopy(changes)
                    consumer = packages_text.replace(f'| `{packages}#1` | `{packages}#start` |',
                        f'| `{packages}#1` | `{packages}#start`, `{desk}#{step}` |', 1)
                    self.assertNotEqual(consumer, packages_text)
                    plan[packages]['sections'] = parse_tasks(consumer, packages)[1]
                    evidence, wait = config_evidence(plan, config, config, config,
                        (desk, working, published, current), (packages, consumer, consumer, consumer))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    attach_milestones(plan, definitions, evidence)
                    self.assertEqual(plan[desk]['milestones'][1]['startable'], ['2.13', '2.14'])
                    self.assertEqual(plan[packages]['milestones'][0]['startable'], ['1.1', '1.2', '1.4'])

    def test_unf_external_acceptance_keeps_required_archive_until_master_removes_edge(self):
        desk, target, packages = 'unf-14-operator-desk', 'unf-15-example', 'unf-13-packages'
        changes, base = unf_without_progress()
        desk_text = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        old = example_change(target, done=True).replace(' | Выполнить шаг |',
            f' | Выполнить шаг |\n| `{target}#accept-1` | `{target}#1`, `{packages}` | Принять результат |', 1)
        old += '\n### Приёмка вехи 1\n\n- [x] 1.2 Зафиксировать приёмку.\n'
        local = old.replace(f', `{packages}` |', ' |', 1)
        self.assertNotEqual(local, old)
        base[target] = {'parts': {'1': {'title': 'Первый шаг'}}}
        for kind in ('step', 'milestone', 'tasks'):
            configs = copy.deepcopy(base)
            desk_working = desk_text
            if kind == 'step':
                desk_working = desk_text.replace(f'| `{desk}#1` | `{desk}#start` |',
                    f'| `{desk}#1` | `{desk}#start`, `{target}#accept-1` |', 1)
            elif kind == 'milestone':
                configs[desk]['parts']['1']['after'].append({'ref': f'{target}#1', 'for': ['1.1']})
            else:
                configs[desk]['parts']['1']['after'].append({'ref': target, 'tasks': ['1.2'], 'for': ['1.1']})
            config_text = json.dumps({'changes': configs}, ensure_ascii=False, indent=2)
            for removed, status in ((False, 'missing'), (False, 'unmarked'), (False, 'marked'), (True, 'missing')):
                with self.subTest(kind=kind, published_removal=removed, archive=status):
                    plan = copy.deepcopy(changes)
                    plan[desk]['sections'] = parse_tasks(desk_working, desk)[1]
                    title, sections = parse_tasks(local, target)
                    plan[target] = {'title': title, 'sections': sections, 'archived': False,
                                    'path': f'openspec/changes/{target}'}
                    evidence, wait = config_evidence(plan, config_text, config_text, config_text,
                        (target, local, old, local if removed else old),
                        (desk, desk_working, desk_working, desk_working))
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    if status != 'missing':
                        evidence[packages] = {'archived': True, 'epicDone': status == 'marked'}
                    attach_milestones(plan, configs, evidence)
                    self.assertEqual('1.1' in plan[desk]['milestones'][0]['startable'], removed or status == 'marked')

    def test_unf_published_only_milestone_keeps_published_selectors_on_config_conflict(self):
        desk, added = 'unf-14-operator-desk', 'unf-15-example'
        changes, base = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        published_tasks = example_change(added, done=True) + '\n## Общий чеклист\n- [ ] 1.2 Открытая задача.\n'

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for scope, note_only in (('change', False), ('change', True), ('milestone', False), ('milestone', True)):
            with self.subTest(scope=scope, note_only=note_only):
                local = copy.deepcopy(base)
                owner = local[desk] if scope == 'change' else local[desk]['parts']['1']
                owner['after'].append({'ref': f'{added}#1', 'for': ['1.1']})
                settings = {'tasks': ['1.'], 'note': 'Уточнить примечание.'} if note_only else {'tasks': ['1.1']}
                local[added] = {'parts': {'1': settings}}
                published = copy.deepcopy(local)
                published[added]['parts']['1'] = {'tasks': ['1.']}
                evidence, wait = config_evidence(changes, text(local), text(base), text(published),
                    (desk, old, old, old), (added, None, None, published_tasks))
                self.assertIsNone(wait)
                self.assertNotIn('mergedConfig', evidence[added])
                self.assertIn('mergedSections', evidence[added])
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(changes, local, evidence)
                first = changes[desk]['milestones'][0]
                condition = next(item for item in first['conditions'] if item['change'] == added)
                self.assertEqual(condition['unseenTasks'], ['1.2'])
                self.assertFalse(condition['done'])
                self.assertNotIn('1.1', first['startable'])
                self.assertIn('1.4', first['startable'])

    def test_unf_published_only_milestone_keeps_cycle_on_config_conflict(self):
        desk, added = 'unf-14-operator-desk', 'unf-15-example'
        changes, base = unf_without_progress()
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        published_tasks = example_change(added).replace(f'| `{added}#start` |',
                            f'| `{added}#start`, `{desk}#1` |', 1)

        def text(config):
            return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

        for scope in ('change', 'milestone'):
            with self.subTest(scope=scope):
                local = copy.deepcopy(base)
                owner = local[desk] if scope == 'change' else local[desk]['parts']['1']
                owner['after'].append({'ref': f'{added}#1', 'for': ['1.1']})
                local[added] = {'parts': {'1': {'tasks': ['1.'], 'note': 'Уточнённое примечание.'}}}
                published = base | {added: {'parts': {'1': {'tasks': ['1.']}}}}
                evidence, wait = config_evidence(changes, text(local), text(base), text(published),
                    (desk, old, old, old), (added, None, None, published_tasks))
                self.assertIsNone(wait)
                self.assertNotIn('mergedConfig', evidence[added])
                evidence.update(published_archives('unf-10-apply-refresh'))
                attach_milestones(changes, local, evidence)
                first = changes[desk]['milestones'][0]
                self.assertFalse(first['startable'])
                self.assertIn('Циклическое условие старта', first['versionWait'])
                self.assertIn(f'{desk}:1.1', first['versionWait'])
                self.assertIn(f'{added}:1.1', first['versionWait'])

    def test_unf_clean_removal_of_change_checks_after_ref_but_archive_preserves_target(self):
        desk, retired = 'unf-14-operator-desk', 'unf-15-example'
        changes, definitions = unf_without_progress()
        target = example_change(retired)
        title, sections = parse_tasks(target, retired)
        target_change = {'title': title, 'sections': sections, 'archived': False,
                         'path': f'openspec/changes/{retired}'}
        old = (HERE.parents[1] / changes[desk]['path'] / 'tasks.md').read_text(encoding='utf-8')
        base = definitions | {retired: {'parts': {'1': {'title': 'Первый шаг'}}}}
        for scope in ('change', 'milestone'):
            linked = copy.deepcopy(base)
            owner = linked[desk] if scope == 'change' else linked[desk]['parts']['1']
            owner['after'].append({'ref': retired, 'for': ['1.1']})

            def text(config):
                return json.dumps({'changes': config}, ensure_ascii=False, indent=2)

            for outcome in ('local_removal', 'published_removal', 'archive', 'conflict'):
                with self.subTest(scope=scope, outcome=outcome):
                    working_plan = copy.deepcopy(changes)
                    if outcome != 'local_removal':
                        working_plan[retired] = copy.deepcopy(target_change)
                    if outcome == 'local_removal':
                        local, published = definitions, linked
                        working, current = None, target
                    elif outcome == 'archive':
                        local, published = linked, base
                        working, current = target, example_change(retired, done=True)
                    else:
                        local, published = linked, definitions
                        working, current = target, None
                        if outcome == 'conflict':
                            working = target.replace('Первый шаг.', 'Уточнённый шаг.')
                            working_plan[retired]['sections'] = parse_tasks(working, retired)[1]
                    evidence, wait = config_evidence(working_plan, text(local), text(base), text(published),
                        (desk, old, old, old), (retired, working, target, current),
                        archived=(retired,) if outcome == 'archive' else ())
                    self.assertIsNone(wait)
                    evidence.update(published_archives('unf-10-apply-refresh'))
                    evidence[retired]['epicDone'] = outcome == 'archive'
                    attach_milestones(working_plan, local, evidence)
                    first = working_plan[desk]['milestones'][0]
                    warning = working_plan[desk]['completionWait'] or ''
                    if outcome in ('local_removal', 'published_removal'):
                        self.assertIn(f'Change {retired} снят, но остался в условии after', warning)
                        self.assertFalse(first['startable'])
                        self.assertFalse(working_plan['unf-13-packages']['milestones'][0]['startable'])
                    else:
                        self.assertNotIn(f'Change {retired} снят', warning)
                        self.assertTrue(working_plan['unf-13-packages']['milestones'][0]['startable'])
                        self.assertEqual('1.1' in first['startable'], outcome == 'archive')

    def test_unf_invalid_json_after_clean_merge_pauses_recommendations(self):
        changes, definitions = unf_without_progress()
        base = '{"changes":{"unf-14":{"after":[\n\n\n\n]}}}\n'
        local = base.replace('[\n', '[\n"unf-11"\n')
        published = base.replace('\n]', '\n"unf-13"\n]')
        master, wait = config_evidence(changes, local, base, published)
        self.assertIn('Некорректный JSON', wait)
        attach_milestones(changes, definitions, master, wait)
        self.assertFalse(any(part['startable'] for change in changes.values()
                             for part in change.get('milestones', [])))

    def test_unf_archive_alias_in_master_does_not_restore_local_dependency(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        ancestor = copy.deepcopy(local[desk])
        published = copy.deepcopy(local[desk])
        ancestor['after'].append('unf-13')
        published['after'].append(packages)
        local[packages]['after'].append(desk)
        master = published_archives('unf-10-apply-refresh')
        master[desk] = {'ancestorConfig': ancestor, 'publishedConfig': published}
        attach_milestones(changes, local, master)
        self.assertEqual(changes[desk]['milestones'][0]['startable'], ['1.1', '1.2', '1.4'])
        self.assertEqual(changes[packages]['milestones'][0]['state'], 'waiting')

    def test_unf_published_after_changes_only_guard_affected_tasks(self):
        changes, definitions = unf_without_progress()
        desk = 'unf-14-operator-desk'
        master = published_archives('unf-10-apply-refresh')
        local = definitions[desk]
        published = copy.deepcopy(local)
        base = copy.deepcopy(local)
        master[desk] = {'ancestorConfig': base, 'publishedConfig': published}
        rule = {'ref': 'unf-11-schedule', 'for': ['2.11']}
        published['after'].append(rule)
        attach_milestones(changes, definitions, master)
        first, second = changes[desk]['milestones']
        self.assertEqual(first['startable'], ['1.1', '1.2', '1.4'])
        self.assertNotIn('configWait', first)
        self.assertEqual(second['configWait'], ['2.11'])

        confirm_steps(changes, master, desk, '1', 'accept-1')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[desk]['milestones'][1]['startable'], ['2.12'])

        # Перенос того же правила на уровень вехи сохраняет его область действия.
        base['after'].append(rule)
        local['after'].append(rule)
        published['after'].remove(rule)
        published['parts']['2']['after'].append(rule)
        attach_milestones(changes, definitions, master)
        second = changes[desk]['milestones'][1]
        self.assertEqual(second['startable'], ['2.12'])
        self.assertNotIn('configWait', second)

        # Снятое в master правило ждёт обновления только там, где осталось в рабочей копии.
        published['parts']['2']['after'].remove(rule)
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[desk]['milestones'][1]['configWait'], ['2.11'])
        self.assertEqual(changes[desk]['milestones'][1]['startable'], ['2.12'])

    def test_unf_final_acceptance_and_version_gate_the_archive_hint(self):
        changes, definitions = unf_without_progress()
        name = 'unf-13-packages'
        master = published_archives('unf-10-apply-refresh')
        published = copy.deepcopy(changes)
        sections = published[name]['sections']
        final_deps = next(deps for s in sections for node, deps in s.get('vertices', [])
                          if node == f'{name}#accept-final')
        final_deps.append('unf-11-schedule')
        confirm_steps(published, master, name, '1', 'accept-1', '2A', '2B', '2C', 'accept-2', '3A', '3B', '3C', 'accept-3')
        confirm_steps(changes, {}, name, 'accept-final')
        master[name]['sections'] = sections
        attach_milestones(changes, definitions, master)
        self.assertIn('предшественники', changes[name]['completionWait'])
        master.update(published_archives('unf-11-schedule'))
        attach_milestones(changes, definitions, master, 'Ожидается повышение версии')
        self.assertEqual(changes[name]['completionWait'], 'Ожидается повышение версии')
        attach_milestones(changes, definitions, master)
        self.assertIsNone(changes[name]['completionWait'])

    def test_unf_dependency_points_to_current_task_after_first_task_removed(self):
        changes, definitions = unf_without_progress()
        name = 'unf-02-system-catalogs'
        master = {}
        published = copy.deepcopy(changes)
        confirm_steps(published, master, name, '1', *steps_before(changes, name, '2K'))
        sections = published[name]['sections']
        removed = next(t for t in tasks(published, name) if t['n'] == '2.25')
        next(s for s in sections if removed in s['items'])['items'].remove(removed)
        master[name].update(sections=sections, obsoleteTasks={(removed['vertex'], removed['n'])})
        attach_milestones(changes, definitions, master)
        part = changes[name]['milestones'][1]
        gate = next(c for c in part['conditions'] if c['label'].startswith(f'{name}#2K:'))
        self.assertEqual(part['startable'], ['2.79', '2.26'])
        self.assertEqual(gate['tasks'], ['2.79', '2.26'])

    def test_unf_fetch_with_extra_pending_master_task_blocks_local_and_external_steps(self):
        changes, definitions = unf_without_progress()
        history, schedule = 'unf-12-history', 'unf-11-schedule'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, history, '1', 'accept-1', '2A', '2B')
        published = copy.deepcopy(changes)
        confirm_steps(published, master, schedule, '1', 'accept-1', '2A', '2B', '2C', '2D')
        section = next(s for s in published[schedule]['sections'] if any(t['n'] == '2.17' for t in s['items']))
        added = {'n': '2.50', 'vertex': f'{schedule}#2D', 'done': False}
        section['items'].append(added)
        master[schedule]['sections'] = published[schedule]['sections']

        def ready():
            attach_milestones(changes, definitions, master)
            return [changes[name]['milestones'][1]['startable'] for name in (schedule, history)]

        self.assertEqual(ready(), [[], []])
        added['done'] = True
        confirm_steps(published, master, schedule, '2D')
        self.assertEqual(ready(), [['2.19', '2.20'], ['2.15', '2.16', '2.17', '2.18']])

    def test_unf_stale_acceptance_respects_new_master_pr_and_final_tasks(self):
        changes, definitions = unf_without_progress()
        packages = 'unf-13-packages'
        master = published_archives('unf-10-apply-refresh')
        published = copy.deepcopy(changes)
        confirm_steps(published, master, packages, '1', 'accept-1', '2A', '2B', '2C')
        confirm_steps(changes, {}, packages, 'accept-2')
        sections = published[packages]['sections']
        graph_section = next(s for s in sections if s.get('vertices'))
        node = f'{packages}#2D'
        graph_section['vertices'].append((node, [f'{packages}#2C']))
        next(deps for accept, deps in graph_section['vertices'] if accept == f'{packages}#accept-2').append(node)
        second = next(s for s in sections if any(t['n'] == '2.1' for t in s['items']))
        second['items'].append({'n': '2.17', 'vertex': node, 'done': False})
        sections[-1]['items'].append({'n': '4.4', 'vertex': f'{packages}#accept-final', 'done': False})
        master[packages]['sections'] = sections

        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[packages]['milestones'][2]['startable'], [])
        self.assertTrue(changes[packages]['hasUnseenMasterTasks'])

        confirm_steps(published, master, packages, '2D')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[packages]['milestones'][2]['startable'], ['3.11', '3.12'])
        self.assertTrue(changes[packages]['hasUnseenMasterTasks'])
        confirm_steps(published, master, packages, 'accept-final')
        attach_milestones(changes, definitions, master)
        self.assertFalse(changes[packages]['hasUnseenMasterTasks'])

    def test_archive_evidence_reads_epic_mark_from_the_same_master(self):
        changes, definitions = unf_without_progress()
        history, desk, epic = 'unf-12-history', 'unf-14-operator-desk', 'unf-00-epic'
        changelist = f'openspec/changes/{epic}/tasks.md\nopenspec/changes/archive/2026-12-14-{history}/tasks.md'
        epic_text = '- [ ] 6.2 `unf-12-history` — История'

        def git(*args):
            command = args[0]
            if command in ('rev-parse', 'merge-base'):
                return subprocess.CompletedProcess(args, 0, 'master-sha', '')
            if command == 'ls-tree':
                self.assertIn('master-sha', args)
                return subprocess.CompletedProcess(args, 0, changelist, '')
            self.assertTrue(args[1].startswith('master-sha:'))
            return subprocess.CompletedProcess(args, 0, epic_text if epic in args[1] else '', '')

        def ready():
            with patch('build.git', side_effect=git), patch('build.version_wait', return_value=None):
                master, _ = master_evidence(changes)
            master.update(published_archives('unf-10-apply-refresh', 'unf-11-schedule'))
            confirm_steps(changes, master, desk, '1', 'accept-1', '2A', '2B')
            attach_milestones(changes, definitions, master)
            return changes[desk]['milestones'][1]['startable']

        next(t for t in tasks(changes, epic) if t['n'] == '6.2')['done'] = True
        self.assertEqual(ready(), ['2.15', '2.16'])
        epic_text = epic_text.replace('[ ]', '[x]')
        self.assertEqual(ready(), ['2.15', '2.16', '2.17', '2.18'])

    def test_missing_master_reports_unknown_archive_status(self):
        changes, definitions = unf_without_progress()
        name = 'unf-05-snapshots'
        changes[name]['archived'] = True
        with patch('build.git', return_value=subprocess.CompletedProcess([], 128, '', 'missing ref')):
            master, wait = master_evidence(changes)
        self.assertIsNone(master)
        self.assertIn('origin/master', wait)
        attach_milestones(changes, definitions, master or {}, wait)
        self.assertTrue(changes[name]['archived'])
        self.assertFalse(any(p['startable'] for c in changes.values() for p in c.get('milestones', [])))

    def test_unf_fetch_with_stale_worktree_skips_merged_steps(self):
        changes, definitions = unf_without_progress()
        desk = 'unf-14-operator-desk'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(copy.deepcopy(changes), master, desk, '1', 'accept-1', '2A')
        attach_milestones(changes, definitions, master)
        first, second = changes[desk]['milestones']
        self.assertEqual(first['state'], 'done')
        self.assertEqual(first['startable'], [])
        self.assertEqual(second['startable'], ['2.13', '2.14'])
        self.assertFalse(any(t['done'] for t in tasks(changes, desk)))

    def test_local_acceptance_depends_on_published_prs_and_version(self):
        changes, definitions = unf_without_progress()
        desk = 'unf-14-operator-desk'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, {}, desk, '1', 'accept-1')

        def startable(wait=None):
            attach_milestones(changes, definitions, master, wait)
            return changes[desk]['milestones'][1]['startable']

        self.assertEqual(startable(), [])
        confirm_steps(changes, master, desk, '1')
        self.assertEqual(startable('Ожидается повышение версии'), [])
        self.assertEqual(startable(), ['2.11', '2.12'])
        self.assertNotIn((desk + '#accept-1', '1.3'), master[desk]['tasks'])

    def test_local_second_milestone_acceptance_needs_all_its_prs(self):
        changes, definitions = unf_without_progress()
        packages = 'unf-13-packages'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, packages, '1', 'accept-1', '2A', '2B')
        confirm_steps(changes, {}, packages, 'accept-2', '2C')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[packages]['milestones'][2]['startable'], [])
        confirm_steps(changes, master, packages, '2C')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[packages]['milestones'][2]['startable'], ['3.11', '3.12'])

    def test_unf_change_after_accepts_objects_and_resolves_archive_cycles(self):
        changes, definitions = unf_without_progress()
        history = 'unf-12-history'
        definitions[history]['after'] = [{'ref': 'unf-10'}, {'ref': 'unf-14', 'optional': True}]
        attach_milestones(changes, definitions, published_archives('unf-10-apply-refresh'))
        self.assertEqual(changes[history]['milestones'][0]['startable'], ['1.1', '1.2', '1.4'])
        definitions[history]['after'] = [{'ref': 'unf-14-operator-desk'}]
        with self.assertRaisesRegex(ValueError, 'Циклическое'):
            attach_milestones(changes, definitions)

    def test_unf_task_after_itself_is_rejected_in_local_config(self):
        desk = 'unf-14-operator-desk'
        for rule in ({'tasks': ['1.1'], 'for': ['1.1']}, {'tasks': ['1.1']},
                     {'ref': f'{desk}#1', 'for': ['1.1']}):
            with self.subTest(rule=rule):
                changes, local = unf_without_progress()
                master = published_archives('unf-10-apply-refresh')
                gate = {**rule, 'optional': True}
                local[desk]['after'].append(gate)
                attach_milestones(changes, local, master)
                self.assertIn('1.1', changes[desk]['milestones'][0]['startable'])
                gate['optional'] = False
                with self.assertRaisesRegex(ValueError, f'{desk}:1.1 → {desk}:1.1|Веха зависит от самой себя'):
                    attach_milestones(changes, local, master)

    def test_unf_change_after_keeps_task_scope(self):
        changes, definitions = unf_without_progress()
        history, schedule = 'unf-12-history', 'unf-11-schedule'
        master = published_archives('unf-10-apply-refresh')

        def ready():
            attach_milestones(changes, definitions, master)
            return changes[history]['milestones'][0]['startable']

        definitions[history]['after'] = [
            'unf-10-apply-refresh', {'ref': 'unf-11', 'tasks': ['2.17'], 'for': ['1.1']}]
        confirm_steps(changes, {}, schedule, '2D')
        self.assertEqual(ready(), ['1.2', '1.4'])
        confirm_steps(changes, master, schedule, '2D')
        self.assertEqual(ready(), ['1.1', '1.2', '1.4'])

        definitions[history]['after'][1] = {'ref': 'unf-11#1', 'for': ['1.1']}
        confirm_steps(changes, master, schedule, '1')
        confirm_steps(changes, {}, schedule, 'accept-1')
        self.assertEqual(ready(), ['1.2', '1.4'])
        confirm_steps(changes, master, schedule, 'accept-1')
        self.assertEqual(ready(), ['1.1', '1.2', '1.4'])
        published = copy.deepcopy(changes[schedule]['sections'])
        first = next(s for s in published if any(t['n'] == '1.3' for t in s['items']))
        first['items'].append({'n': '1.5', 'vertex': f'{schedule}#accept-1', 'done': False})
        master[schedule]['sections'] = published
        self.assertEqual(ready(), ['1.2', '1.4'])

    def test_unf_section_selector_includes_published_tasks_absent_locally(self):
        changes, definitions = unf_without_progress()
        history, schedule = 'unf-12-history', 'unf-11-schedule'
        master = published_archives('unf-10-apply-refresh')
        published = copy.deepcopy(changes)
        confirm_steps(published, master, schedule, '1', 'accept-1')
        first = next(s for s in published[schedule]['sections'] if any(t['n'] == '1.3' for t in s['items']))
        added = {'n': '1.5', 'vertex': f'{schedule}#accept-1', 'done': False}
        first['items'].append(added)
        master[schedule]['sections'] = published[schedule]['sections']
        dependency = {'ref': schedule, 'tasks': ['1.'], 'for': ['1.1']}
        definitions[history]['after'] = ['unf-10-apply-refresh', dependency]

        def part():
            attach_milestones(changes, definitions, master)
            return changes[history]['milestones'][0]

        self.assertEqual(part()['startable'], ['1.2', '1.4'])
        gate = next(c for c in part()['conditions'] if c['change'] == schedule)
        self.assertEqual(gate['unseenTasks'], ['1.5'])
        dependency['tasks'] = ['1.3']
        self.assertEqual(part()['startable'], ['1.1', '1.2', '1.4'])
        dependency['tasks'] = ['1.5']
        self.assertEqual(part()['startable'], ['1.2', '1.4'])
        confirm_steps(published, master, schedule, 'accept-1')
        self.assertEqual(part()['startable'], ['1.1', '1.2', '1.4'])
        dependency['tasks'] = ['1.']
        self.assertEqual(part()['startable'], ['1.1', '1.2', '1.4'])

    def test_unf_explicit_milestone_selector_checks_full_published_scope(self):
        changes, definitions = unf_without_progress()
        history, schedule = 'unf-12-history', 'unf-11-schedule'
        master = published_archives('unf-10-apply-refresh')
        published = copy.deepcopy(changes)
        confirm_steps(published, master, schedule, '1', 'accept-1')
        first = next(s for s in published[schedule]['sections'] if any(t['n'] == '1.3' for t in s['items']))
        first['items'].append({'n': '1.5', 'vertex': f'{schedule}#1', 'done': False})
        master[schedule]['sections'] = published[schedule]['sections']
        settings = definitions[schedule]['parts']['1']
        settings['tasks'] = ['1.']
        definitions[history]['after'] = [
            'unf-10-apply-refresh', {'ref': f'{schedule}#1', 'for': ['1.1']}]

        def available():
            attach_milestones(changes, definitions, master)
            phase = changes[history]['milestones'][0]
            gate = next(c for c in phase['conditions'] if c['change'] == schedule)
            return phase['startable'], gate['unseenTasks']

        self.assertEqual(available(), (['1.2', '1.4'], ['1.5']))
        settings['tasks'] = [t['n'] for t in tasks(changes, schedule) if t.get('vertex') == f'{schedule}#1']
        self.assertEqual(available(), (['1.1', '1.2', '1.4'], []))
        settings['tasks'].append('1.3')
        # Селектор включает приёмку. Её обязательный PR ждёт также 1.5 из master.
        self.assertEqual(available(), (['1.2', '1.4'], []))
        settings['tasks'] = ['1.']
        confirm_steps(published, master, schedule, '1')
        self.assertEqual(available(), (['1.1', '1.2', '1.4'], []))

    def test_unf_published_milestone_selector_change_guards_dependencies_until_update(self):
        changes, definitions = unf_without_progress()
        history, schedule = 'unf-12-history', 'unf-11-schedule'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, schedule, '1')
        local = definitions[schedule]
        local['parts']['1']['tasks'] = ['1.1', '1.2', '1.4']
        published = copy.deepcopy(local)
        master[schedule].update(ancestorConfig=copy.deepcopy(local), publishedConfig=published)
        published['parts']['1']['tasks'] = ['1.']
        definitions[history]['after'] = [
            'unf-10-apply-refresh', {'ref': f'{schedule}#1', 'for': ['1.1']}]

        attach_milestones(changes, definitions, master)
        phase = changes[schedule]['milestones'][0]
        self.assertEqual(phase['state'], 'waiting')
        self.assertIn('изменился состав или порядок задач вехи', phase['versionWait'])
        self.assertEqual(changes[history]['milestones'][0]['startable'], ['1.2', '1.4'])

        local['parts']['1']['tasks'] = ['1.']
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[schedule]['milestones'][0]['startable'], ['1.3'])
        self.assertEqual(changes[history]['milestones'][0]['startable'], ['1.2', '1.4'])
        confirm_steps(changes, master, schedule, 'accept-1')
        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[history]['milestones'][0]['startable'], ['1.1', '1.2', '1.4'])

    def test_unf_narrowing_milestone_locally_cannot_release_cross_change_after(self):
        packages, desk = 'unf-13-packages', 'unf-14-operator-desk'
        changes, local = unf_without_progress()
        local[packages]['parts']['1']['tasks'] = ['1.']
        local[packages]['parts']['2']['tasks'] = ['2.']
        published = copy.deepcopy(local[packages])
        local[desk]['after'].append({'ref': f'{packages}#1', 'for': ['1.1']})
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, packages, '1')
        sections = copy.deepcopy(changes[packages]['sections'])
        master[packages].update(sections=sections, ancestorSections=sections,
                                ancestorConfig=published, publishedConfig=published)
        local[packages]['parts']['1']['tasks'] = ['1.1', '1.2', '1.4']
        local[packages]['parts']['2']['tasks'] = ['1.3', '2.']

        attach_milestones(changes, local, master)
        part = changes[desk]['milestones'][0]
        gate = next(c for c in part['conditions'] if c['target'] == f'{packages}#1')
        self.assertEqual(gate['unseenTasks'], ['1.3'])
        self.assertEqual(part['startable'], ['1.2', '1.4'])
        master[packages]['publishedConfig'] = copy.deepcopy(local[packages])
        attach_milestones(changes, local, master)
        self.assertEqual(changes[desk]['milestones'][0]['startable'], ['1.1', '1.2', '1.4'])

    def test_unf_published_sequential_mode_prevents_parallel_start_until_update(self):
        changes, definitions = unf_without_progress()
        name = 'unf-02-system-catalogs'
        master = {}
        confirm_steps(changes, master, name, '1', '2A', '2B')
        published = copy.deepcopy(definitions[name])
        del definitions[name]['sequentialSteps']
        master[name].update(ancestorConfig=copy.deepcopy(definitions[name]), publishedConfig=published,
                            sections=copy.deepcopy(changes[name]['sections']))

        attach_milestones(changes, definitions, master)
        first, second, _ = changes[name]['milestones']
        self.assertEqual(first['state'], 'done')
        self.assertEqual(second['state'], 'waiting')
        self.assertEqual(second['startable'], [])
        self.assertIn('изменился состав или порядок задач вехи', second['versionWait'])

        definitions[name]['sequentialSteps'] = True
        attach_milestones(changes, definitions, master)
        next_step = catalog_steps(changes, name)[2]
        expected = [t['n'] for t in tasks(changes, name) if t.get('vertex') == f'{name}#{next_step}']
        self.assertEqual(changes[name]['milestones'][1]['startable'], expected)

    def test_unf_inherited_acceptance_mark_cannot_override_reopening_in_master(self):
        changes, definitions = unf_without_progress()
        name = 'unf-13-packages'
        master = published_archives('unf-10-apply-refresh')
        confirm_steps(changes, master, name, '1', 'accept-1', '2A', '2B', '2C', 'accept-2')
        ancestor = copy.deepcopy(changes)
        published = copy.deepcopy(changes)
        remote_task = next(t for t in tasks(published, name) if t['n'] == '2.4')
        remote_task['done'] = False
        master[name]['tasks'].remove((remote_task['vertex'], remote_task['n']))
        master[name].update(sections=published[name]['sections'], ancestorSections=ancestor[name]['sections'])

        attach_milestones(changes, definitions, master)
        self.assertEqual(changes[name]['milestones'][1]['reopenedTasks'], ['2.4'])
        self.assertEqual(changes[name]['milestones'][1]['state'], 'waiting')
        self.assertEqual(changes[name]['milestones'][2]['startable'], [])

        # После обновления ветки проверку можно заново пройти и отметить локально.
        master[name]['ancestorSections'] = copy.deepcopy(published[name]['sections'])
        attach_milestones(published, definitions, master)
        self.assertEqual(published[name]['milestones'][1]['startable'], ['2.4'])
        confirm_steps(published, {}, name, 'accept-2')
        attach_milestones(published, definitions, master)
        self.assertEqual(published[name]['milestones'][2]['startable'], ['3.11', '3.12'])

    def test_unf_readiness_waits_for_product_bump_across_planning_merges(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)

            def git(*args):
                subprocess.run(['git', '-c', 'core.fsmonitor=false', '-C', tmp, *args],
                               check=True, capture_output=True, timeout=15)

            def publish(path, body, title):
                file = repo / path
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_text(body, encoding='utf-8')
                git('add', path)
                git('-c', 'user.name=Test', '-c', 'user.email=test@example.org',
                    '-c', 'commit.gpgSign=false', 'commit', '-m', title)
                git('update-ref', 'refs/remotes/origin/master', 'HEAD')

            with patch('build.HERE', repo / 'openspec/roadmap'):
                git('init')
                publish('README.md', 'start', 'init')
                version = 'src/server/Directory.Build.props'
                publish(version, '<Version>3.6.16</Version>', 'version')
                publish('openspec/notes.md', '1', 'План поставки')
                with patch.dict(os.environ, {'GIT_CONFIG_COUNT': '1',
                                            'GIT_CONFIG_KEY_0': 'i18n.logOutputEncoding',
                                            'GIT_CONFIG_VALUE_0': 'cp1251'}):
                    self.assertIsNone(master_evidence({})[1])
                publish('test.txt', '1', 'explicit [skip bump]')
                self.assertIsNone(master_evidence({})[1])
                publish('test.txt', '2', 'product')
                self.assertIsNotNone(master_evidence({})[1])
                publish('docs/tz/notes.md', '2', 'plan')
                self.assertIsNotNone(master_evidence({})[1])
                publish(version, '<Version>3.6.17</Version>', 'manual patch')
                self.assertIn('version:minor', master_evidence({})[1])
                # Git считает первый доступный снимок в мелкой истории добавлением файла версии.
                product = subprocess.check_output(['git', '-C', tmp, 'rev-parse', 'HEAD~2'], text=True)
                shallow = repo / '.git' / 'shallow'
                shallow.write_text(product, encoding='ascii', newline='\n')
                self.assertIn('историю', master_evidence({})[1])
                shallow.unlink()
                manual = subprocess.check_output(['git', '-C', tmp, 'rev-parse', 'HEAD'], text=True).strip()
                self.assertIsNone(master_evidence({}, manual)[1])
                publish('test.txt', '3', 'next product')
                self.assertIsNotNone(master_evidence({}, manual)[1])
                publish(version, '<Version>3.7.0</Version>', 'bump [skip bump]')
                self.assertIsNone(master_evidence({})[1])
                name = 'unf-02-system-catalogs'
                unconfigured = 'unf-03-construction-profile'
                path = f'openspec/changes/{name}/tasks.md'
                publish(path, '## 2. Веха\n### PR 2K. Шаг\n- [ ] 2.79 Перенос\n- [ ] 2.80 Удаление\n', 'plan')
                publish(f'openspec/changes/{unconfigured}/tasks.md', '## 1. PR 1\n- [ ] 1.1 Новый шаг\n', 'plan')
                cfg = 'milestones-unf.json'
                publish(f'openspec/roadmap/{cfg}', '{"changes":{"unf-02":{"after":[]}}}', 'plan')
                git('branch', 'working-plan')
                publish(path, '## 2. Веха\n### PR 2L. Шаг\n- [x] 2.79 Перенос\n', 'revise plan')
                publish(f'openspec/roadmap/{cfg}', '{"changes":{"unf-02":{"after":["unf-04"]}}}', 'revise plan')
                git('checkout', 'working-plan')
                master, wait = master_evidence({name}, conditions=cfg)
                self.assertIsNone(wait)
                self.assertEqual(master[name]['obsoleteTasks'], {(f'{name}#2K', '2.79'), (f'{name}#2K', '2.80')})
                self.assertEqual(master[name]['tasks'], {(f'{name}#2L', '2.79')})
                self.assertEqual(master[name]['ancestorConfig']['after'], [])
                self.assertEqual(master[name]['publishedConfig']['after'], ['unf-04'])
                git('checkout', '--detach', 'refs/remotes/origin/master')
                synced, wait = master_evidence({name, unconfigured}, conditions=cfg)
                self.assertIsNone(wait)
                self.assertEqual(synced[name]['ancestorSections'], synced[name]['sections'])
                self.assertEqual(synced[name]['ancestorConfig'], master[name]['publishedConfig'])
                self.assertEqual(synced[name]['publishedConfig'], master[name]['publishedConfig'])
                self.assertNotIn('publishedConfig', synced[unconfigured])

    def test_unf_catalog_pr_steps_belong_to_their_parent_milestones(self):
        changes = load(UNF_CHANGE)
        definitions = json.loads((HERE / 'milestones-unf.json').read_text(encoding='utf-8'))['changes']
        attach_milestones(changes, definitions)
        first, second, third = changes['unf-02-system-catalogs']['milestones']
        self.assertEqual(first['label'], 'PR 1')
        for part, first_step, last_step, accepted in ((second, '2A', '2U', '2.4'), (third, '3A', '3F', '3.4')):
            self.assertEqual(part['label'], f'Веха {part["number"]}')
            self.assertTrue(part['prSteps'][0].startswith(f'PR {first_step}.'))
            self.assertTrue(part['prSteps'][-1].startswith(f'PR {last_step}.'))
            self.assertIn(accepted, part['tasks'])

    def test_unf_catalog_follows_existing_pr_sequence(self):
        changes, definitions = unf_without_progress()
        catalogs, access = 'unf-02-system-catalogs', 'unf-04-access'
        master = {}

        def parts():
            attach_milestones(changes, definitions, master)
            return changes[catalogs]['milestones'][1:]

        def numbers(step):
            return [t['n'] for t in tasks(changes, catalogs) if t.get('vertex') == f'{catalogs}#{step}']

        confirm_steps(changes, master, catalogs, '1', '2A')
        definitions[catalogs]['parts']['2']['inProgress'] = '2B'
        self.assertEqual(parts()[0]['state'], 'active')
        confirm_steps(changes, master, catalogs, '2B')
        steps = catalog_steps(changes, catalogs)
        transition = steps[steps.index('2B') + 1:steps.index('2C') + 1]
        if numbers('2B1'):
            self.assertIn('2B1', transition[:-1])
        for step in transition:
            self.assertEqual(parts()[0]['startable'], numbers(step))
            if step != '2C':
                confirm_steps(changes, {}, catalogs, step)
                self.assertEqual(parts()[0]['startable'], [])
                confirm_steps(changes, master, catalogs, step)

        confirm_steps(changes, master, catalogs, *steps[:steps.index('2S2')])
        self.assertEqual(parts()[0]['startable'], [])
        master.update(published_archives(access))
        self.assertEqual(parts()[0]['startable'], numbers('2S2'))
        confirm_steps(changes, master, catalogs, *steps)
        self.assertEqual(parts()[0]['startable'], numbers('accept-2'))
        self.assertEqual(parts()[1]['startable'], [])
        confirm_steps(changes, {}, catalogs, 'accept-2')
        self.assertEqual(parts()[1]['state'], 'partial')
        for step in ('3A', '3B', '3C', '3D', '3E', '3F'):
            self.assertEqual(parts()[1]['startable'], numbers(step))
            if step == '3A':
                confirm_steps(changes, {}, catalogs, step)
                self.assertEqual(parts()[1]['startable'], [])
            # Подтверждение видно и в рабочей копии без галочек слияния.
            confirm_steps(copy.deepcopy(changes), master, catalogs, step)
        self.assertEqual(parts()[1]['startable'], numbers('accept-3'))
        confirm_steps(changes, {}, catalogs, 'accept-3')
        self.assertEqual(parts()[1]['state'], 'done')

    def test_unf_link_http_acceptance_needs_published_commands(self):
        changes, definitions = unf_without_progress()
        links = 'unf-06-links'
        master = published_archives('unf-03-construction-profile', 'unf-05-snapshots')

        def parts():
            attach_milestones(changes, definitions, master)
            return changes[links]['milestones'][1:]

        confirm_steps(changes, master, links, '1', '2A', '2B', '2C', '2D')
        confirm_steps(changes, {}, links, 'accept-1')
        self.assertEqual(parts()[0]['startable'], ['2.1', '2.2', '2.3', '2.4', '2.5'])
        confirm_steps(changes, {}, links, 'accept-2')
        self.assertEqual(parts()[1]['startable'], ['3.11', '3.12'])
        confirm_steps(changes, master, links, '3A')
        confirm_steps(changes, {}, links, '3B')
        self.assertEqual(parts()[1]['startable'], [])
        confirm_steps(changes, master, links, '3B')
        self.assertEqual(parts()[1]['startable'], ['3.1', '3.2', '3.3'])

    def test_pull_request_status_does_not_close_openspec_dependencies(self):
        changes, definitions = unf_without_progress()
        catalogs = 'unf-02-system-catalogs'
        access = 'unf-04-access'
        snapshots = 'unf-05-snapshots'
        for name, state in ((catalogs, 'merged'), (access, 'review')):
            definitions[name]['parts']['1']['pullRequest'] = {'number': 123, 'state': state}

        attach_milestones(changes, definitions)
        self.assertEqual(changes[catalogs]['milestones'][0]['state'], 'merged')
        self.assertEqual(changes[access]['milestones'][0]['state'], 'review')
        self.assertEqual(changes[catalogs]['milestones'][1]['state'], 'waiting')

        for task in tasks(changes, catalogs):
            task['done'] = task['n'].startswith('1.')
        attach_milestones(changes, definitions)
        self.assertEqual(changes[catalogs]['milestones'][0]['state'], 'done')
        self.assertEqual(changes[catalogs]['milestones'][1]['state'], 'partial')
        self.assertEqual(changes['unf-05-snapshots']['milestones'][0]['state'], 'waiting')

        definitions[snapshots]['parts']['1']['inProgress'] = True
        attach_milestones(changes, definitions)
        self.assertEqual(changes[snapshots]['milestones'][0]['state'], 'waiting')

        changes['unf-01-odata-contract']['archived'] = True
        changes[access]['archived'] = True
        attach_milestones(changes, definitions)
        self.assertEqual(changes[snapshots]['milestones'][0]['state'], 'active')
        self.assertEqual(changes[snapshots]['milestones'][0]['startable'], [])

    def test_mobile_release_gate_and_independent_first_milestones(self):
        mobile = load(MOBILE_CHANGE)
        definitions = json.loads((HERE / 'milestones-5.json').read_text(encoding='utf-8'))['changes']
        for change in mobile.values():
            change['archived'] = False
            for section in change['sections']:
                for task in section['items']:
                    task['done'] = False

        def states():
            attach_milestones(mobile, definitions)
            return {part['id']: part['state'] for change in mobile.values()
                    for part in change.get('milestones', [])}

        self.assertEqual(set(states().values()), {'waiting'})
        release_gate = next(t for t in tasks(mobile, 'mob-00-epic') if t['n'] == '0.1')
        release_gate['done'] = True
        self.assertEqual({key for key, state in states().items() if state == 'ready'},
                         {'mob-01-field-contract#1', 'mob-06-offline-entry#1'})
        self.assertEqual(states()['mob-06-offline-entry#2'], 'waiting')
        for task in tasks(mobile, 'mob-06-offline-entry'):
            if task['n'].startswith('1.'):
                task['done'] = True
        self.assertEqual(states()['mob-06-offline-entry#1'], 'done')
        self.assertEqual(states()['mob-06-offline-entry#2'], 'waiting')
        transition = next(t for t in tasks(mobile, 'mob-06-offline-entry') if t['n'] == '0.1')
        transition['done'] = True
        self.assertEqual(states()['mob-06-offline-entry#2'], 'ready')

    def test_mobile_instance_identity_blocks_queue_until_provider_archive(self):
        mobile = load(MOBILE_CHANGE)
        definitions = json.loads((HERE / 'milestones-5.json').read_text(encoding='utf-8'))['changes']
        provider = 'mob-07-1-instance-identity'
        consumer = 'mob-07-android-join'
        mobile[provider]['archived'] = False
        mobile[consumer]['archived'] = False
        for name in (provider, consumer):
            for task in tasks(mobile, name):
                task['done'] = False

        def part(name):
            attach_milestones(mobile, definitions)
            return mobile[name]['milestones'][0]

        self.assertEqual(part(provider)['state'], 'ready')
        self.assertEqual(part(consumer)['state'], 'partial')
        self.assertEqual(part(consumer)['startable'], ['1.1', '1.2'])
        for task in tasks(mobile, provider):
            task['done'] = True
        self.assertEqual(part(provider)['state'], 'done')
        self.assertEqual(part(consumer)['state'], 'partial')
        mobile[provider]['archived'] = True
        self.assertEqual(part(consumer)['state'], 'ready')
        self.assertEqual(part(consumer)['startable'], ['1.1', '1.2', '1.3'])

    def test_mobile_replacement_blocks_only_queue_recovery_until_release_and_archive(self):
        mobile = load(MOBILE_CHANGE)
        definitions = json.loads((HERE / 'milestones-5.json').read_text(encoding='utf-8'))['changes']
        provider = 'mob-08-1-device-replacement'
        consumer = 'mob-08-background-sync'
        epic = 'mob-00-epic'
        for name in (provider, consumer):
            mobile[name]['archived'] = False
            for task in tasks(mobile, name):
                task['done'] = False

        def task(name, number):
            return next(t for t in tasks(mobile, name) if t['n'] == number)

        def part(name):
            attach_milestones(mobile, definitions)
            return mobile[name]['milestones'][0]

        epic_mark = task(epic, '3.1a')
        epic_mark['done'] = False
        bump = task(provider, '0.2')
        independent = ['1.1', '1.2', '1.3', '1.4', '1.5']
        self.assertEqual(part(provider)['startable'], ['1.1', '1.2', '1.3', '1.5'])
        self.assertEqual(part(consumer)['startable'], independent)
        self.assertIn('2.1', mobile[consumer]['commonTasks'])
        task(provider, '0.1')['done'] = True
        self.assertIn('1.4', part(provider)['startable'])

        for number in independent:
            task(consumer, number)['done'] = True
        task(consumer, '2.1')['done'] = True
        for provider_task in tasks(mobile, provider):
            provider_task['done'] = provider_task['n'] != '0.2'
        self.assertEqual(part(provider)['state'], 'done')
        self.assertEqual(part(consumer)['state'], 'waiting')
        bump['done'] = True
        self.assertEqual(part(consumer)['startable'], [])

        mobile[provider]['archived'] = True
        self.assertEqual(part(consumer)['startable'], [])
        epic_mark['done'] = True
        self.assertEqual(part(consumer)['startable'], ['1.6'])
        bump['done'] = False
        self.assertEqual(part(consumer)['startable'], [])

    @classmethod
    def setUpClass(cls):
        cls.base = load()
        # A fixed workflow situation, independent of future progress in the actual project.
        for name in ('work-18-crew', 'work-19-period-closure', 'work-21-review-ui'):
            cls.base[name]['archived'] = False
            for task in tasks(cls.base, name):
                task['done'] = name == 'work-18-crew' and task['n'].startswith(('1.', '3.'))
        cls.definitions = json.loads((HERE / 'milestones.json').read_text(encoding='utf-8'))['changes']

    def build(self, changes=None, definitions=None):
        changes = copy.deepcopy(changes if changes is not None else self.base)
        attach_milestones(changes, definitions if definitions is not None else self.definitions)
        return changes

    def test_all_tasks_appear_once_and_every_active_change_is_documented(self):
        changes = self.build()
        for name, change in changes.items():
            if name.endswith('00-epic'):
                continue
            assigned = change['commonTasks'] + [n for p in change['milestones'] for n in p['tasks']]
            self.assertCountEqual(assigned, [t['n'] for t in tasks(changes, name)], name)
            self.assertEqual(len(assigned), len(set(assigned)), name)
            if not change['archived']:
                self.assertTrue(all(p['documented'] for p in change['milestones']), name)

    def test_crew_server_done_panel_waiting_without_waiting_for_archive(self):
        changes = self.build()
        server, panel = changes['work-18-crew']['milestones']
        self.assertEqual(server['state'], 'done')
        self.assertEqual(panel['state'], 'waiting')
        self.assertFalse(changes['work-18-crew']['archived'])
        server_condition = next(c for c in panel['conditions'] if c['target'] == server['id'])
        self.assertTrue(server_condition['done'])

    def test_panel_readiness_follows_live_checkboxes_not_saved_status(self):
        source = copy.deepcopy(self.base)
        for name in ('work-21-review-ui', 'work-18-crew'):
            for task in tasks(source, name):
                if name.startswith('work-21') or task['n'] == '2.1':
                    task['done'] = True
        panel = self.build(source)['work-18-crew']['milestones'][1]
        self.assertEqual(panel['state'], 'ready')
        self.assertEqual(panel['startable'], ['2.2', '2.3'])
        # A changed prerequisite blocks the panel again, with no edits to metadata.
        tasks(source, 'work-18-crew')[0]['done'] = False
        self.assertEqual(self.build(source)['work-18-crew']['milestones'][1]['state'], 'waiting')

    def test_partial_pr_does_not_block_server_on_future_client(self):
        parts = self.build()['work-19-period-closure']['milestones']
        self.assertEqual(parts[0]['state'], 'partial')
        self.assertIn('1.1', parts[0]['startable'])
        self.assertNotIn('1.4', parts[0]['startable'])
        self.assertNotIn('1.5', parts[0]['startable'])
        # PR 2 needs only the mechanism, not PR 1's future UI or version inventory test.
        source = copy.deepcopy(self.base)
        for t in tasks(source, 'work-19-period-closure'):
            if t['n'] in ('1.1', '1.2'):
                t['done'] = True
        self.assertEqual(self.build(source)['work-19-period-closure']['milestones'][1]['state'], 'ready')

    def test_preserves_removed_pr_number_and_combines_sections_of_one_pr(self):
        changes = self.build()
        self.assertEqual([p['number'] for p in changes['work-09-module-exchange']['milestones']], [2])
        first = changes['plan-05-grand-smeta-reader']['milestones'][0]
        self.assertIn('1.1', first['tasks'])
        self.assertIn('2.1', first['tasks'])
        self.assertNotIn('4.1', first['tasks'])

    def test_unknown_conditions_are_never_recommended(self):
        definitions = copy.deepcopy(self.definitions)
        del definitions['work-18']
        changes = self.build(definitions=definitions)
        self.assertEqual(changes['work-18-crew']['milestones'][1]['state'], 'unknown')
        self.assertEqual(changes['work-18-crew']['milestones'][1]['startable'], [])
        source = copy.deepcopy(self.base)
        source['work-99-empty'] = {'title': 'Ещё нет задач', 'sections': [], 'archived': False,
                                   'path': 'openspec/changes/work-99-empty'}
        self.assertEqual(self.build(source)['work-99-empty']['milestones'][0]['state'], 'unknown')

    def test_rejects_dangling_task_and_dependency_cycle(self):
        definitions = copy.deepcopy(self.definitions)
        definitions['work-18']['parts']['1']['after'] = [{'tasks': ['404']}]
        with self.assertRaisesRegex(ValueError, 'Не найдены задачи'):
            self.build(definitions=definitions)
        definitions = copy.deepcopy(self.definitions)
        definitions['work-18']['parts']['1']['after'] = ['work-18#2']
        with self.assertRaisesRegex(ValueError, 'Циклическое'):
            self.build(definitions=definitions)
        definitions['work-18']['parts']['1']['after'] = ['work-18#1']
        with self.assertRaisesRegex(ValueError, 'самой себя'):
            self.build(definitions=definitions)

    def test_selectors_do_not_confuse_1_1_with_1_10(self):
        picked = select([{'n': '1.1'}, {'n': '1.10'}, {'n': '1.1a'}], ['1.1'])
        self.assertEqual(picked, [{'n': '1.1'}])

    def test_changes_with_shared_short_prefix_require_their_full_names(self):
        changes = self.build()
        self.assertTrue(changes[WORK_25]['milestones'][0]['documented'])
        self.assertTrue(changes[WORK_25_1]['milestones'][0]['documented'])
        with self.assertRaisesRegex(ValueError, 'Неоднозначный.*work-25'):
            self.build(definitions={'work-25': {}})

    def test_current_completion_preserves_the_archive_snapshot(self):
        changes = self.build()
        for name, count in [('work-00-epic', 37), (WORK_25_1, 12)]:
            self.assertTrue(changes[name]['archived'], name)
            self.assertEqual([t['done'] for t in tasks(changes, name)], [True] * count, name)
        old_tasks = tasks(changes, WORK_25)
        self.assertTrue(changes[WORK_25]['archived'])
        self.assertEqual(len(old_tasks), 15)
        unchecked = {t['n']: t['completedBy'] for t in old_tasks if not t['done']}
        self.assertEqual({n: t['tasks'] for n, t in unchecked.items()}, {
            '1.1': ['1.1', '1.2'], '1.5': ['1.3', '1.4', '1.5'], '1.6': ['2.1', '2.2', '2.3'],
        })
        self.assertTrue(all(t['change'] == WORK_25_1 and t['done'] for t in unchecked.values()))
        self.assertEqual(changes[WORK_25]['milestones'][0]['state'], 'done')

    def test_completion_requires_source_archive_and_its_named_tasks(self):
        for archived, unchecked, expected in [(False, None, set()), (True, '1.4', {'1.1', '1.6'})]:
            with self.subTest(archived=archived, unchecked=unchecked):
                source = copy.deepcopy(self.base)
                source[WORK_25_1]['archived'] = archived
                for task in tasks(source, WORK_25_1):
                    task['done'] = task['n'] != unchecked
                changes = self.build(source)
                old_tasks = tasks(changes, WORK_25)
                self.assertEqual({t['n'] for t in old_tasks if t.get('completedBy', {}).get('done')}, expected)
                part = changes[WORK_25]['milestones'][0]
                self.assertEqual(part['state'], 'waiting')
                self.assertEqual(part['startable'], [])

    def test_rejects_dangling_or_cyclic_completion_links(self):
        for mapping in [{'404': ['1.1']}, {'1.1': ['404']}]:
            with self.subTest(mapping=mapping):
                definitions = copy.deepcopy(self.definitions)
                definitions[WORK_25]['completedBy']['tasks'] = mapping
                with self.assertRaisesRegex(ValueError, 'не найдена задача.*404'):
                    self.build(definitions=definitions)
        definitions = copy.deepcopy(self.definitions)
        definitions[WORK_25_1]['completedBy'] = {
            'change': WORK_25, 'label': 'Work-25', 'tasks': {'1.2': ['1.1']},
        }
        with self.assertRaisesRegex(ValueError, 'Циклическое'):
            self.build(definitions=definitions)

    def test_every_claude_date_keeps_its_original_task_key(self):
        marks = json.loads((HERE / 'claude-marks.json').read_text(encoding='utf-8'))['marks']
        keys = {name + ':' + t['n'] for name in self.base for t in tasks(self.base, name)}
        self.assertEqual(len(marks), 453)
        self.assertTrue(set(marks) <= keys)
        # History cannot override unchecked current tasks.
        key = next(key for key in marks if not key.startswith(('plan-00-epic:', 'work-00-epic:')))
        name, number = key.split(':')
        source = copy.deepcopy(self.base)
        next(t for t in tasks(source, name) if t['n'] == number)['done'] = False
        changed = self.build(source)
        self.assertFalse(next(t for t in tasks(changed, name) if t['n'] == number)['done'])


if __name__ == '__main__':
    unittest.main()
