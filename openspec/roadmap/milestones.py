"""Вехи PR и зависимости из задач OpenSpec с отметками поставки."""
import re

PR = re.compile(r'\bPR\s+(\d+)\b', re.I)


def matches_selector(number, selector):
    return number == selector or (not selector or selector.endswith('.')) and number.startswith(selector)


def select(tasks, selectors):
    selected = []
    for selector in selectors:
        found = [t for t in tasks if matches_selector(t['n'], selector)]
        if not found:
            raise ValueError(f'Не найдены задачи по условию {selector!r}')
        selected.extend(t for t in found if t not in selected)
    return selected


def attach_completions(changes, configs, tasks_by_change, resolve):
    graph = {}
    for name, config in configs.items():
        if 'completedBy' not in config:
            continue
        completion = config['completedBy']
        source_name = resolve(completion['change'])
        source = changes[source_name]
        own_tasks = {t['n']: t for t in tasks_by_change[name]}
        source_tasks_by_number = {t['n']: t for t in tasks_by_change[source_name]}
        for number, numbers in completion['tasks'].items():
            if not numbers:
                raise ValueError(f'{name}:{number}: нужны задачи, закрывающие остаток')
            try:
                task = own_tasks[number]
                source_tasks = [source_tasks_by_number[n] for n in numbers]
            except KeyError as error:
                raise ValueError(f'{name} → {source_name}: не найдена задача {error}') from error
            graph[(name, number)] = {(source_name, n) for n in numbers}
            task['completedBy'] = {
                'change': source_name, 'label': completion['label'],
                'tasks': numbers,
                'done': source['archived'] and all(task_checked(t) for t in source_tasks),
            }
    return graph


def task_checked(task):
    return task.get('merged', False) or (task['done'] and not task.get('reopened', False))


def task_done(task):
    return task_checked(task) or task.get('completedBy', {}).get('done', False)


def condition_spec(raw):
    return {'ref': raw} if isinstance(raw, str) else dict(raw)


def infer_parts(change, config):
    parts = {}
    for section in change['sections']:
        match = PR.search(section['title'])
        if not match and section.get('prSteps'):
            match = re.match(r'^(\d+)\.\s', section['title'])
        if not match or not section['items'] or re.search('Верификация|в каждом PR', section['title'], re.I):
            continue
        part = parts.setdefault(match[1], {'title': section['title'], 'items': [], 'prSteps': []})
        part['items'].extend(section['items'])
        part['prSteps'].extend(section.get('prSteps', []))
    if not parts:
        sections = change['sections']
        body = [item for s in sections if not re.search(r'Верификация|^0\.', s['title'], re.I)
                for item in s['items']]
        number = str(config.get('fallbackPart', 1))
        parts[number] = {'title': change['title'], 'items': body or [t for s in sections for t in s['items']]}
    return parts


def task_key(task):
    return task.get('vertex'), task['n']


def declared_vertices(name, sections, config):
    for section in sections:
        if config.get('sequentialSteps') and section.get('prSteps'):
            steps = [f'{name}#{step}' for step in step_ids(section['prSteps'])]
            acceptance = f'{name}#accept-{section["title"].split(".", 1)[0]}'
            yield steps[0], []
            yield from ((current, [previous]) for previous, current in zip(steps, steps[1:]))
            yield acceptance, steps
        else:
            yield from section.get('vertices', [])


def step_ids(headings):
    return [heading.split()[1].rstrip('.') for heading in headings]


def sequence_conflicts(local, ancestor, published):
    working, before, current = (step_ids(part.get('prSteps', [])) for part in (local, ancestor, published))
    return current != working and current != before and working != before


def start_archives(config, name):
    rules = (condition_spec(raw) for raw in config.get('after', []))
    return [rule.get('ref', name) for rule in rules
            if not (rule.get('optional') or rule.get('for') or 'tasks' in rule or '#' in rule.get('ref', name))]


def pr_dependencies(changes, configs, tasks_by_change, resolve, removed_edges):
    vertices = {}
    vertex_tasks = {}
    for name, change in changes.items():
        if name.endswith('-00-epic'):
            continue
        for node, deps in declared_vertices(name, change['sections'], configs.get(name, {})):
            if node in vertices or node.partition('#')[0] != name:
                raise ValueError(f'Неверный или повторный идентификатор {node}')
            vertices[node] = [ref for ref in deps if ref not in removed_edges.get(node, ())]
        for task in tasks_by_change[name]:
            if node := task.get('vertex'):
                vertex_tasks.setdefault(node, []).append(task['n'])

    conditions = {name: [] for name in changes}
    if not vertices:
        return conditions, vertices, {}
    graph = dict(vertices)
    for name in changes:
        owned = [node for node in vertices if node.partition('#')[0] == name]
        # Условия отдельных задач и вех проверяются ниже в графе задач.
        graph[f'{name}#start'] = [resolve(ref) for ref in start_archives(configs.get(name, {}), name)]
        graph[name] = [f'{name}#start', *owned]
    for node, deps in vertices.items():
        name = node.partition('#')[0]
        if not vertex_tasks.get(node):
            raise ValueError(f'У вершины {node} нет чеклиста')
        for ref in deps:
            if ref not in graph:
                raise ValueError(f'Неизвестный предшественник {node}: {ref}')
            if ref == f'{name}#start':
                continue
            target, _, step = ref.partition('#')
            condition = {'ref': target, 'for': vertex_tasks[node]}
            if step:
                label = 'приёмка зафиксирована' if step.startswith('accept-') else 'подтверждено в master'
                condition.update(step=ref, tasks=vertex_tasks[ref], label=f'{ref}: {label}')
            conditions[name].append(condition)
    check_cycles(graph)
    return conditions, vertices, graph


def after_key(condition):
    return (condition.get('ref'), condition.get('step'),
            tuple(sorted(condition['tasks'])) if 'tasks' in condition else None)


def required_after(config, part, task):
    scopes = {'change': config.get('after', ()),
              'milestone': config.get('parts', {}).get(part, {}).get('after', ())}
    conditions = ((scope, condition_spec(raw)) for scope, rules in scopes.items() for raw in rules)
    return {(scope, after_key(c)) for scope, c in conditions if not c.get('optional') and (
                not c.get('for') or any(matches_selector(task, selector) for selector in c['for']))}


def effective_after_keys(local, source, part, task):
    if part is None:
        return set()
    placed = required_after(local, part, task)
    if 'publishedConfig' in source:
        before = required_after(source['ancestorConfig'], part, task)
        current = required_after(source['publishedConfig'], part, task)
        # Одинаковое условие может одновременно действовать на уровне change и вехи.
        placed = (placed - (before - current)) | (current - before)
    return {key for _, key in placed}


def published_after_changes(local, source, local_part, part, task):
    effective = effective_after_keys(local, source, part, task)
    working = {key for _, key in required_after(local, local_part, task)}
    return effective - working, working - effective


def published_partition_changed(local, source, part, inferred, published_part):
    if 'publishedConfig' not in source:
        return False

    nested = inferred.get('prSteps') or published_part.get('prSteps')
    fallback = 'prSteps' not in inferred

    def partition(config):
        value = config.get('parts', {}).get(part, {}).get('tasks')
        return (None if value is None else frozenset(value),
                bool(config.get('sequentialSteps')) if nested else None,
                str(config.get('fallbackPart', 1)) if fallback else None)

    published = partition(source['publishedConfig'])
    return published != partition(source['ancestorConfig']) and published != partition(local)


def snapshot_graph_config(local, source):
    def options(config):
        return {'sequentialSteps': bool(config.get('sequentialSteps')),
                'fallbackPart': str(config.get('fallbackPart', 1))}

    before = options(source.get('ancestorConfig', local))
    published = options(source.get('publishedConfig', local))
    # Сопоставляем оба снимка по одним правилам вывода вех и рёбер.
    # Неизменившийся в master параметр не отменяет настройку рабочей ветки.
    return {key: published[key] if published[key] != before[key] else value
            for key, value in options(local).items()}


def attach_milestones(changes, definitions, master=None, version_wait=None):
    def resolve(short):
        if short in changes:
            return short
        matches = [name for name in changes if name.startswith(short + '-')]
        if len(matches) != 1:
            raise ValueError(f'Неоднозначный или неизвестный change: {short}')
        return matches[0]

    configs = {resolve(short): value for short, value in definitions.items()}
    tasks_by_change = {name: [t for s in change['sections'] for t in s['items']]
                       for name, change in changes.items()}
    evidence = master if master is not None else {}
    master_parts = {}
    ancestor_parts = {}
    master_pending = {}
    ancestor_task_keys = {}
    master_vertices = {}
    ancestor_vertices = {}
    sequential = set()
    for name, tasks in tasks_by_change.items():
        source = evidence.get(name, {})
        snapshot_config = snapshot_graph_config(configs.get(name, {}), source)
        if snapshot_config['sequentialSteps']:
            sequential.add(name)
        confirmed = source.get('tasks', ())
        previously_closed = set()
        if 'sections' in source:
            sections = source['sections']
            master_parts[name] = infer_parts({**changes[name], 'sections': sections}, snapshot_config)
            master_pending[name] = {task_key(t) for s in sections for t in s['items'] if not t['done']}
            master_vertices.update(declared_vertices(name, sections, snapshot_config))
        if 'ancestorSections' in source:
            sections = source['ancestorSections']
            ancestor_parts[name] = infer_parts({**changes[name], 'sections': sections}, snapshot_config)
            ancestor_vertices.update(declared_vertices(name, sections, snapshot_config))
            ancestor_task_keys[name] = {task_key(t) for s in sections for t in s['items']}
            previously_closed = {task_key(t) for s in sections for t in s['items'] if t['done']}
        reopened = previously_closed & master_pending.get(name, set())
        local_numbers = {t['n'] for t in tasks}
        changes[name]['hasUnseenMasterTasks'] = any(
            number not in local_numbers for _, number in master_pending.get(name, ()))
        for task in tasks:
            task['merged'] = task_key(task) in confirmed
            task['obsolete'] = task_key(task) in source.get('obsoleteTasks', ())
            task['reopened'] = task['done'] and task_key(task) in reopened
        changes[name]['hasObsoleteTasks'] = any(t['obsolete'] for t in tasks)
    removed_edges = {node: set(ancestor_vertices.get(node, [])) - set(deps)
                     for node, deps in master_vertices.items()}
    internal, vertices, pr_graph = pr_dependencies(changes, configs, tasks_by_change, resolve, removed_edges)
    graph = attach_completions(changes, configs, tasks_by_change, resolve)

    def part_memberships(sections_key=None, config_key=None, *, headings_only=False):
        by_part, by_task = {}, {}
        for name, change in changes.items():
            source = evidence.get(name, {})
            if sections_key and sections_key not in source:
                continue
            sections = source[sections_key] if sections_key else change['sections']
            config = {} if headings_only else configs.get(name, {})
            if config_key:
                config = source.get(config_key, config)
            numbers = {t['n'] for section in sections for t in section['items']}
            by_part[name], by_task[name] = {}, dict.fromkeys(numbers)
            for part, inferred in infer_parts({**change, 'sections': sections}, config).items():
                settings = config.get('parts', {}).get(part, {})
                members = ({n for n in numbers if any(matches_selector(n, selector) for selector in settings['tasks'])}
                           if 'tasks' in settings else {t['n'] for t in inferred['items']})
                by_part[name][part] = members
                by_task[name].update(dict.fromkeys(members, part))
        return by_part, by_task

    published_parts, published_task_parts = part_memberships('sections', 'publishedConfig')
    ancestor_memberships, _ = part_memberships('ancestorSections', 'ancestorConfig')
    _, working_task_parts = part_memberships()
    _, ancestor_on_published = part_memberships('sections', 'ancestorConfig')
    _, local_on_published = part_memberships('sections')
    _, ancestor_on_local = part_memberships(config_key='ancestorConfig')
    _, published_on_local = part_memberships(config_key='publishedConfig')
    _, ancestor_headings = part_memberships('ancestorSections', headings_only=True)
    _, published_headings = part_memberships('sections', headings_only=True)
    _, local_headings = part_memberships(headings_only=True)

    # На каждом чеклисте сравниваем три настройки состава по одним номерам задач.
    def project_parts(before, working, published):
        return {name: {n: working[name][n] if working[name][n] != before[name][n] else part
                       for n, part in placements.items()}
                for name, placements in published.items()}

    effective_parts = project_parts(ancestor_on_published, local_on_published, published_task_parts)
    projected_local = project_parts(ancestor_on_local, working_task_parts, published_on_local)
    local_numbers = {name: {t['n'] for t in tasks if not t['obsolete']} for name, tasks in tasks_by_change.items()}
    unseen_tasks = {
        name: {n for _, n in pending} - local_numbers[name]
        for name, pending in master_pending.items()
    }
    for name, numbers in local_numbers.items():
        placements = effective_parts.setdefault(name, {})
        ancestors = ancestor_headings.get(name, {})
        published = published_headings.get(name, {})
        for n in numbers:
            heading = local_headings[name][n]
            # Выбираем чеклист по переносу строки между разделами. Селекторы уже
            # применены к обоим чеклистам и на выбор самого чеклиста не влияют.
            if n not in placements or (heading != published[n] and (n not in ancestors or heading != ancestors[n])):
                placements[n] = projected_local[name][n]

    after_deltas = {}
    config_waits = {}
    selection_waits = set()
    sequence_waits = set()
    sequence_steps = set()
    for name, change in changes.items():
        if name.endswith('-00-epic'):
            continue
        tasks = tasks_by_change[name]
        config = configs.get(name, {})
        source = evidence.get(name, {})
        parts = infer_parts(change, config)
        assigned = set()
        change['milestones'] = []
        for number, inferred in sorted(parts.items(), key=lambda p: int(p[0])):
            explicit = config.get('parts', {}).get(number, {})
            selected = select(tasks, explicit['tasks']) if 'tasks' in explicit else inferred['items']
            ids = [t['n'] for t in selected]
            deltas = {}
            for task in selected:
                if task['obsolete']:
                    continue
                n = task['n']
                part = effective_parts[name][n]
                deltas[n] = published_after_changes(config, source, number, part, n)
            after_deltas[(name, number)] = deltas
            config_waits[(name, number)] = [n for n, delta in deltas.items() if any(delta)]
            published_part = master_parts.get(name, {}).get(number, {})
            if published_partition_changed(config, source, number, inferred, published_part):
                selection_waits.add((name, number))
            ancestor_part = ancestor_parts.get(name, {}).get(number)
            if name in sequential and ancestor_part and published_part and sequence_conflicts(inferred, ancestor_part, published_part):
                sequence_waits.add((name, number))
            if assigned.intersection(ids):
                raise ValueError(f'{name}: задача назначена нескольким PR')
            assigned.update(ids)
            title = explicit.get('title', inferred['title'])
            title = re.sub(r'^\d+\.\s*', '', title)
            title = re.sub(r'^PR\s+\d+\s*:\s*', '', title, flags=re.I)
            title = re.sub(r'\s*\(PR\s+\d+\)', '', title, flags=re.I)
            steps = inferred.get('prSteps', [])
            if name in sequential:
                sequence_steps.update(f'{name}#{step}' for step in step_ids(steps))
            change['milestones'].append({
                'id': f'{name}#{number}', 'number': int(number), 'title': title,
                'label': f'Веха {number}' if steps else f'PR {number}', 'prSteps': steps,
                'tasks': ids, 'conditions': [], 'documented': name in configs,
                'note': explicit.get('note', ''),
            })
            published_steps = published_part.get('prSteps', [])
            if name in sequential:
                sequence_steps.update(f'{name}#{step}' for step in step_ids(published_steps))
            old_steps = ancestor_parts.get(name, {}).get(number, {}).get('prSteps', [])
            if published_steps and published_steps != steps and published_steps != old_steps:
                change['milestones'][-1]['publishedSteps'] = published_steps
            if pull_request := explicit.get('pullRequest'):
                change['milestones'][-1]['pullRequest'] = pull_request
        change['commonTasks'] = [t['n'] for t in tasks if t['n'] not in assigned]

    def archive_done(name):
        if master is None:
            return changes[name]['archived']
        source = evidence.get(name, {})
        return source.get('archived', False) and source.get('epicDone', False)

    def extra_pending(name, part, picked, external=False):
        remote = master_pending.get(name, ())
        settings = configs.get(name, {}).get('parts', {}).get(part, {})
        if 'tasks' in settings:
            pending = {number for _, number in remote
                       if any(matches_selector(number, selector) for selector in settings['tasks'])}
        else:
            items = master_parts.get(name, {}).get(part, {}).get('items', [])
            pending = {t['n'] for t in items if not t['done']}
        if external and 'publishedConfig' in evidence.get(name, {}):
            published_scope = published_parts.get(name, {}).get(part, ())
            pending.update(number for _, number in remote if number in published_scope)
        return pending - {t['n'] for t in picked}

    def published_checklist_done(node):
        name, _, step = node.partition('#')
        if not step:
            return name in changes and archive_done(name)
        if step == 'start':
            return True
        confirmed = evidence.get(name, {}).get('tasks', ())
        return any(key[0] == node for key in confirmed) and not any(
            key[0] == node for key in master_pending.get(name, ()))

    def new_published_prerequisites(node):
        local = vertices.get(node, ())
        before = ancestor_vertices.get(node, ())
        return [ref for ref in master_vertices.get(node, ())
                if ref not in before and ref not in local]

    def sequential_prefix_done(node):
        if node not in sequence_steps:
            return True
        visited = {node}
        remaining = [node]
        while remaining:
            current = remaining.pop()
            refs = ([*vertices[current], *new_published_prerequisites(current)]
                    if current in vertices else master_vertices.get(current, ()))
            for ref in refs:
                if ref not in sequence_steps or ref in visited:
                    continue
                if not published_checklist_done(ref) or any(
                    not task['merged'] for task in tasks_by_change[ref.partition('#')[0]]
                    if task.get('vertex') == ref and not task['obsolete']
                ):
                    return False
                visited.add(ref)
                remaining.append(ref)
        return True

    def published_step_done(node):
        return published_checklist_done(node) and sequential_prefix_done(node)

    def pending_published_prerequisites(node):
        return [ref for ref in new_published_prerequisites(node) if not published_step_done(ref)]

    def step_done(node, own):
        name, _, step = node.partition('#')
        if not step:
            return archive_done(name)
        if step == 'start':
            return True
        picked = [t for t in tasks_by_change[name] if t.get('vertex') == node and not t['obsolete']]
        if not picked:
            return False
        local = {task_key(t) for t in picked}
        if any(key[0] == node and key not in local for key in master_pending.get(name, ())):
            return False
        if pending_published_prerequisites(node):
            return False
        # Приёмку после слияния записывают в рабочей копии следующего PR.
        if name == own and step.startswith('accept-'):
            phase = (name, step.removeprefix('accept-'))
            if phase in selection_waits or phase in sequence_waits or config_waits.get(phase):
                return False
            return (all(task_done(t) for t in picked)
                    and all(step_done(ref, own) for ref in vertices.get(node, ())))
        return all(t['merged'] for t in picked) and sequential_prefix_done(node)

    def selector_done(picked, target, own):
        if master is None:
            return all(task_done(t) for t in picked)
        for task in picked:
            node = task.get('vertex')
            if target == own and node in vertices and node.partition('#')[2].startswith('accept-'):
                if not step_done(node, own):
                    return False
            elif not task['merged']:
                return False
        return True

    def selected_condition(target, selectors, own):
        local = tasks_by_change[target]
        confirmed = set(evidence.get(target, {}).get('tasks', ()))
        published = confirmed | master_pending.get(target, set())
        picked, remote = [], set()
        for selector in selectors:
            in_worktree = [t for t in local if matches_selector(t['n'], selector)]
            in_master = {key for key in published if matches_selector(key[1], selector)}
            if not in_worktree and not in_master:
                raise ValueError(f'Не найдены задачи по условию {selector!r}')
            picked.extend(t for t in in_worktree if not t['obsolete'] and t not in picked)
            remote.update(in_master)
        # Дополнительные задачи из master проверяем даже при отстающем tasks.md.
        remote_only = remote - {task_key(t) for t in picked}
        labels = list(dict.fromkeys([t['n'] for t in picked] + sorted({n for _, n in remote_only})))
        pending_remote = remote_only - confirmed
        done = bool(picked or remote) and not pending_remote and selector_done(picked, target, own)
        return picked, labels, sorted({n for _, n in pending_remote}), done

    def condition(raw, own):
        raw = condition_spec(raw)
        ref, _, number = raw.get('ref', own).partition('#')
        target_name = resolve(ref)
        target = changes[target_name]
        target_tasks = tasks_by_change[target_name]
        target_id = target_name + '#' + number if number else None
        pending_remote = []
        if number:
            part = next((m for m in target['milestones'] if m['id'] == target_id), None)
            if part is None:
                raise ValueError(f'Неизвестная веха {target_id}')
            picked = [t for t in select(target_tasks, part['tasks']) if not t['obsolete']]
            pending_remote = sorted(extra_pending(target_name, number, picked, external=target_name != own))
            phase = (target_name, number)
            done = (bool(picked) and not pending_remote and phase not in selection_waits and phase not in sequence_waits
                    and not config_waits[phase]
                    and selector_done(picked, target_name, own))
            label = f'{target_name} / {part["label"]}: задачи выполнены'
        elif 'tasks' in raw:
            if step := raw.get('step'):
                picked = select(target_tasks, raw['tasks'])
                done = step_done(step, own)
                labels = [t['n'] for t in picked if not t['obsolete']]
            else:
                picked, labels, pending_remote, done = selected_condition(target_name, raw['tasks'], own)
            label = f'{target_name}: задачи ' + (', '.join(labels) or 'сверьте состав в origin/master')
        else:
            picked = []
            done = archive_done(target_name)
            label = (f'{target_name}: архив и отметка зонтика в master'
                     if master is not None else f'{target_name}: change архивирован')
        visible = sorted((t for t in picked if not t['obsolete']), key=lambda t: t['merged'])
        return {
            'change': target_name, 'target': target_id, 'tasks': [t['n'] for t in visible],
            'explicitTasks': bool(number) or 'tasks' in raw,
            'unseenTasks': pending_remote,
            'label': raw.get('label', label), 'done': done, 'optional': raw.get('optional', False),
            'for': raw.get('for'), 'source': target['path'] + '/tasks.md',
        }

    local_after_keys = {}
    for name, change in changes.items():
        if 'milestones' not in change:
            continue
        config = configs.get(name, {})
        tasks = tasks_by_change[name]
        shared = []
        for raw in config.get('after', []):
            spec = condition_spec(raw)
            if spec.get('for'):
                spec['for'] = [t['n'] for t in select(tasks, spec['for'])]
            shared.append(spec)
        for part in change['milestones']:
            settings = config.get('parts', {}).get(str(part['number']), {})
            step_dependencies = []
            for rules, configured in ((shared, True), (internal[name], False)):
                for raw in rules:
                    applies = [n for n in raw.get('for', []) if n in part['tasks']]
                    key = after_key(raw) if configured else None
                    if applies:
                        step_dependencies.append(({**raw, 'for': applies}, key))
                    elif not raw.get('for'):
                        step_dependencies.append((raw, key))
            step_dependencies.extend((raw, after_key(condition_spec(raw))) for raw in settings.get('after', []))
            gates = [(condition(raw, name), key) for raw, key in step_dependencies]
            all_part_tasks = select(tasks, part['tasks'])
            part_tasks = [t for t in all_part_tasks if not t['obsolete']]
            for c, _ in gates:
                if not c['optional'] and c['target'] == part['id']:
                    raise ValueError(f'Веха зависит от самой себя: {part["id"]}')
                applies = select(all_part_tasks, c['for']) if c['for'] else part_tasks
                c['applies'] = [t['n'] for t in applies if not t['obsolete']]
            gates = [(c, key) for c, key in gates if c['applies']]
            local_after_keys[(name, part['number'])] = [key for _, key in gates]
            conditions = [c for c, _ in gates]
            part['conditions'] = conditions
            pending = [t['n'] for t in part_tasks if not task_done(t)]
            reopened_tasks = [t['n'] for t in part_tasks if t['reopened']]
            if reopened_tasks:
                part['reopenedTasks'] = reopened_tasks
            config_wait = config_waits[(name, str(part['number']))]
            task_wait = extra_pending(name, str(part['number']), part_tasks)
            selection_wait = (name, str(part['number'])) in selection_waits
            sequence_wait = (name, str(part['number'])) in sequence_waits
            if config_wait:
                part['configWait'] = config_wait
            if sequence_wait:
                part['versionWait'] = 'Порядок PR изменён и в рабочей ветке, и в origin/master. Согласуйте последовательность.'
            elif selection_wait:
                part['versionWait'] = 'В origin/master изменился состав или порядок задач вехи. Обновите рабочую ветку.'
            elif task_wait:
                part['versionWait'] = 'В origin/master есть незакрытые задачи этой вехи. Обновите рабочую ветку и пересоберите карту.'
            elif version_wait and pending:
                part['versionWait'] = version_wait
            blocked = {n for c in conditions if not c['done'] and not c['optional'] for n in c['applies']}
            blocked.update(t['n'] for t in part_tasks if 'completedBy' in t or t['reopened'])
            blocked.update(config_wait)
            for task in part_tasks:
                if refs := pending_published_prerequisites(task.get('vertex')):
                    blocked.add(task['n'])
                    part.setdefault('publishedWait', {})[task['n']] = refs
            part['startable'] = [n for n in pending if n not in blocked]
            active = settings.get('inProgress')
            active_step = isinstance(active, str) and any(
                t.get('vertex') == f'{name}#{active}' and t['n'] in part['startable']
                for t in part_tasks)
            if not part_tasks:
                part['state'] = 'unknown'
            elif not pending and not (config_wait or task_wait or selection_wait or sequence_wait) and (not internal[name] or not blocked):
                part['state'] = 'done'
            elif version_wait or task_wait or selection_wait or sequence_wait:
                part['state'] = 'waiting'
                part['startable'] = []
            elif pull_request := part.get('pullRequest'):
                part['state'] = pull_request['state']
                part['startable'] = []
            elif not part['documented']:
                part['state'] = 'unknown'
                part['startable'] = []
            elif not part['startable']:
                part['state'] = 'waiting'
            elif active is True or active_step:
                part['state'] = 'active'
                part['startable'] = []
            elif blocked.intersection(pending):
                part['state'] = 'partial'
            else:
                part['state'] = 'ready'

        final = f'{name}#accept-final'
        change['completionWait'] = version_wait
        if not version_wait and (final in vertices or final in master_vertices) and not step_done(final, name):
            change['completionWait'] = 'Итоговая проверка или её предшественники ещё не подтверждены.'

    # Проверка графа именно задач: зависимость на часть PR не блокирует весь PR.
    def waiting_refs(gate):
        if gate['done']:
            return set()
        if gate['explicitTasks']:
            return {(gate['change'], number) for number in [*gate['tasks'], *gate['unseenTasks']]}
        return {gate['change']}

    def published_scope_changed(target_id):
        if not target_id:
            return False
        target, _, part = target_id.partition('#')
        if target in published_parts and target in ancestor_memberships:
            if published_parts[target].get(part, set()) != ancestor_memberships[target].get(part, set()):
                return True
        published = published_task_parts.get(target, {})
        working = working_task_parts[target]
        effective = effective_parts[target]
        return (any((published[n] == part) != (effective[n] == part) for n in unseen_tasks.get(target, ()))
                or any((working[n] == part) != (effective[n] == part) for n in local_numbers[target]))

    def waiting_milestone_refs(target_id, own):
        if not target_id:
            return None
        target, _, part = target_id.partition('#')
        if target not in published_task_parts:
            return None
        local = {t['n']: t for t in tasks_by_change[target] if not t['obsolete']}
        # Локально перенесённую задачу проверяем в её новой вехе, даже если
        # старый шаг всё ещё числится незакрытым в master.
        remote = master_pending.get(target, set()) - {task_key(t) for t in local.values()}
        pending = {n for _, n in remote}
        pending.update(n for n, t in local.items() if not selector_done([t], target, own))
        return {(target, n) for n in pending if effective_parts[target].get(n) == part}

    def published_waiting_refs(rules, name):
        refs = set()
        for ref, step, tasks in rules:
            try:
                target, _, part = (ref or name).partition('#')
                if part:
                    target = resolve(target)
                    milestone_refs = waiting_milestone_refs(f'{target}#{part}', name)
                    if milestone_refs is not None:
                        refs.update(milestone_refs)
                        continue
                raw = {key: value for key, value in (('ref', ref), ('step', step), ('tasks', tasks))
                       if value is not None}
                refs.update(waiting_refs(condition(raw, name)))
            except ValueError:
                # Ссылка, которую ещё нельзя раскрыть, ждёт обновления плана.
                continue
        return refs

    waiting_graph = {}
    added_after = False
    for name, change in changes.items():
        config = configs.get(name, {})
        source = evidence.get(name, {})
        unassigned = {t['n'] for t in tasks_by_change[name] if not t.get('vertex')}
        for part in change.get('milestones', []):
            part_number = str(part['number'])
            deltas = after_deltas[(name, part_number)]
            for c, key in zip(part['conditions'], local_after_keys[(name, part['number'])]):
                if c['optional']:
                    continue
                needs = c['tasks'] if c['explicitTasks'] else [t['n'] for t in tasks_by_change[c['change']]]
                for n in c['applies']:
                    # В старых чеклистах ручная отметка без вершины открывает всю веху.
                    key_task = (name, n)
                    manual_gate = not c['for'] and n in unassigned
                    refs = {(c['change'], other) for other in needs}
                    if manual_gate:
                        refs.discard(key_task)
                    graph.setdefault(key_task, set()).update(refs)
                    if key is not None and key not in deltas[n][1] and published_scope_changed(c['target']):
                        # То же правило может получить новые рёбра после изменения состава его цели.
                        deltas[n][0].add(key)
                    elif not c['done'] and key not in deltas[n][1]:
                        refs = waiting_milestone_refs(c['target'], name)
                        if refs is None:
                            refs = waiting_refs(c)
                        if manual_gate:
                            refs.discard(key_task)
                        waiting_graph.setdefault(key_task, set()).update(refs)
            for n, (new_rules, _) in deltas.items():
                if refs := published_waiting_refs(new_rules, name):
                    waiting_graph.setdefault((name, n), set()).update(refs)
                    added_after = True
        # Добавляем рёбра задач, у которых в рабочем графе ещё нет вехи.
        outside = {n for n in local_numbers[name] if working_task_parts[name][n] is None}
        for n in outside | unseen_tasks.get(name, set()):
            if (part := effective_parts[name][n]) is not None:
                rules = effective_after_keys(config, source, part, n)
                if refs := published_waiting_refs(rules, name):
                    waiting_graph.setdefault((name, n), set()).update(refs)
                    added_after = True
    check_cycles(graph)

    added = {node: pending_published_prerequisites(node) for node in vertices.keys() | master_vertices.keys()}
    published_owners = {
        vertex for name, pending in master_pending.items() for vertex, n in pending - ancestor_task_keys.get(name, set())
        if n in unseen_tasks[name] and vertex in master_vertices
    }
    # Задача вне вехи остаётся частью своего PR. Проверяем связи графа PR
    # и после обновления чеклиста, когда разница с master уже исчезла.
    if vertices or master_vertices or added_after:
        combined = {node: set(refs) for node, refs in waiting_graph.items()}
        step_edges = {node: set(refs) | set(added[node]) for node, refs in vertices.items()}
        # Вершины, которых ещё нет в рабочей копии, тоже могут замыкать цикл.
        remote_steps = master_vertices.keys() - ancestor_vertices.keys()
        remote_steps.update(published_owners)
        remote_steps.update(ref for refs in added.values() for ref in refs if ref in master_vertices)
        remote_steps.difference_update(vertices)
        while remote_steps:
            node = remote_steps.pop()
            if node in step_edges:
                continue
            refs = {ref for ref in master_vertices[node] if not published_step_done(ref)}
            step_edges[node] = refs
            remote_steps.update(ref for ref in refs if ref in master_vertices and ref not in step_edges)
        for node, refs in pr_graph.items():
            if node not in vertices:
                name, _, marker = node.partition('#')
                source = evidence.get(name, {})
                if marker == 'start' and 'publishedConfig' in source:
                    before = set(start_archives(source['ancestorConfig'], name))
                    current = set(start_archives(source['publishedConfig'], name))
                    local = set(start_archives(configs.get(name, {}), name))
                    refs = []
                    for ref in (local - (before - current)) | (current - before):
                        try:
                            refs.append(resolve(ref))
                        except ValueError:
                            continue
                combined.setdefault(node, set()).update(refs)
        for node, refs in step_edges.items():
            combined.setdefault(node, set()).update(refs)
            combined.setdefault(node.partition('#')[0], set()).add(node)
        for name, tasks in tasks_by_change.items():
            # Номер задачи задаёт её вершину в графе. Если в рабочей ветке
            # задачу перенесли, прежний шаг из master не должен стать её вторым владельцем.
            membership = {t['n']: t.get('vertex') for t in tasks if not t['obsolete']}
            for vertex, number in master_pending.get(name, ()):
                membership.setdefault(number, vertex)
            for number, vertex in membership.items():
                key = (name, number)
                combined.setdefault(name, set()).add(key)
                if vertex in step_edges:
                    combined[vertex].add(key)
                    combined.setdefault(key, set()).update(step_edges[vertex])
            if archive_done(name):
                combined[name] = set()
        try:
            check_cycles(combined)
        except ValueError as error:
            notice = f'{error}. Согласуйте граф рабочей ветки и origin/master.'
            for change in changes.values():
                if 'completionWait' not in change:
                    continue
                change['completionWait'] = notice
                for part in change['milestones']:
                    if part['state'] != 'done':
                        part['versionWait'] = notice
                        part['state'] = 'waiting'
                        part['startable'] = []


def check_cycles(graph):
    trail, visiting, visited = [], set(), set()

    def walk(node):
        if node in visiting:
            cycle = trail[trail.index(node):] + [node]
            chain = ' → '.join(':'.join(ref) if isinstance(ref, tuple) else ref for ref in cycle)
            raise ValueError(f'Циклическое условие старта: {chain}')
        if node in visited:
            return
        visiting.add(node)
        trail.append(node)
        for dependency in graph.get(node, []):
            walk(dependency)
        trail.pop()
        visiting.remove(node)
        visited.add(node)

    for node in graph:
        walk(node)
