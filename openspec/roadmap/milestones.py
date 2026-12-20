"""Вехи PR и зависимости из задач OpenSpec с отметками поставки."""
import re

PR = re.compile(r'\bPR\s+(\d+)\b', re.I)


def matches_selector(number, selector):
    return number == selector or (not selector or selector.endswith('.')) and number.startswith(selector)


def select(tasks, selectors, *, known_numbers=()):
    selected = []
    for selector in selectors:
        found = [t for t in tasks if matches_selector(t['n'], selector)]
        if not found and not any(matches_selector(number, selector) for number in known_numbers):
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


def merged_assignments(name, numbers, inferred, config, *, validate):
    """Применяем селекторы к физическим разделам задач."""
    assigned = dict.fromkeys(numbers)
    for part in sorted(inferred, key=int):
        selectors = config.get('parts', {}).get(part, {}).get('tasks')
        members = inferred[part]
        if selectors is not None:
            members = {}
            for selector in selectors:
                matches = [n for n in numbers if matches_selector(n, selector)]
                if validate and not matches:
                    raise ValueError(f'{name}, веха {part}: не найдены задачи по условию {selector!r} '
                                     'в итоговом чеклисте. Согласуйте состав вех.')
                members.update(dict.fromkeys(matches))
        for number in members:
            previous = assigned[number]
            if validate and previous is not None:
                raise ValueError(f'{name}:{number} назначена нескольким PR после слияния условий '
                                 f'(вехи {previous} и {part}). Согласуйте состав вех.')
            assigned[number] = part
    return assigned


def declared_vertices(name, sections, config):
    for section in sections:
        if config.get('sequentialSteps') and section.get('prSteps'):
            steps = [f'{name}#{step}' for step in step_ids(section['prSteps'])]
            acceptance = f'{name}#accept-{section["title"].split(".", 1)[0]}'
            start = f'{name}#start'
            yield steps[0], [start]
            yield from ((current, [previous, start]) for previous, current in zip(steps, steps[1:]))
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


def pr_dependencies(changes, configs, tasks_by_change, resolve, removed_edges, published_targets):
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
                if ref in published_targets:
                    # Предшественника нет в локальном чеклисте. Состояние читаем из master.
                    continue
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

    if 'mergedConfig' in source:
        return options(source['mergedConfig'])
    before = options(source.get('ancestorConfig', local))
    published = options(source.get('publishedConfig', local))
    # Сопоставляем оба снимка по одним правилам вывода вех и рёбер.
    # Неизменившийся в master параметр не отменяет настройку рабочей ветки.
    return {key: published[key] if published[key] != before[key] else value
            for key, value in options(local).items()}


def attach_milestones(changes, definitions, master=None, version_wait=None):
    tasks_by_change = {name: [t for s in change['sections'] for t in s['items']]
                       for name, change in changes.items()}
    evidence = master if master is not None else {}
    removed_changes = {name for name, source in evidence.items() if source.get('removedInMerge')}
    # Опубликованные цели нужны для проверки связей, но их нет на карте рабочей ветки.
    published_only = {name: {'title': name} for name, source in evidence.items()
                      if name not in changes and source.get('publishedPath')}
    catalog_changes = changes | published_only
    planned_changes = catalog_changes.keys() - removed_changes

    def resolve_name(short, names):
        if short in names:
            return short
        matches = [name for name in names if name.startswith(short + '-')]
        if len(matches) != 1:
            raise ValueError(f'Неоднозначный или неизвестный change: {short}')
        return matches[0]

    def resolve(short):
        return resolve_name(short, catalog_changes)

    configs = {resolve(short): value for short, value in definitions.items()}
    master_parts = {}
    ancestor_parts = {}
    master_pending = {}
    master_task_keys = {}
    ancestor_task_keys = {}
    master_vertices = {}
    ancestor_vertices = {}
    sequential = set()
    for name, change in catalog_changes.items():
        source = evidence.get(name, {})
        snapshot_config = snapshot_graph_config(configs.get(name, {}), source)
        if snapshot_config['sequentialSteps']:
            sequential.add(name)
        confirmed = source.get('tasks', ())
        previously_closed = set()
        if 'sections' in source:
            sections = source['sections']
            master_parts[name] = infer_parts({**change, 'sections': sections}, snapshot_config)
            master_task_keys[name] = {task_key(t) for s in sections for t in s['items']}
            master_pending[name] = {task_key(t) for s in sections for t in s['items'] if not t['done']}
            master_vertices.update(declared_vertices(name, sections, snapshot_config))
        if 'ancestorSections' in source:
            sections = source['ancestorSections']
            ancestor_parts[name] = infer_parts({**change, 'sections': sections}, snapshot_config)
            ancestor_vertices.update(declared_vertices(name, sections, snapshot_config))
            ancestor_task_keys[name] = {task_key(t) for s in sections for t in s['items']}
            previously_closed = {task_key(t) for s in sections for t in s['items'] if t['done']}
        if name not in tasks_by_change:
            continue
        tasks = tasks_by_change[name]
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
    published_targets = published_only.keys() | {f'{name}#start' for name in published_only}
    published_targets.update(master_vertices)
    internal, vertices, pr_graph = pr_dependencies(changes, configs, tasks_by_change, resolve, removed_edges,
                                                 published_targets)
    graph = attach_completions(changes, {name: configs[name] for name in changes if name in configs},
                               tasks_by_change, lambda short: resolve_name(short, changes))

    # При односторонней правке JSON итоговые условия известны и без git merge-file.
    assignment_configs = {}
    for name, source in evidence.items():
        if 'mergedConfig' in source:
            assignment_configs[name] = source['mergedConfig']
        elif 'publishedConfig' in source:
            local = configs.get(name, {})
            if source['publishedConfig'] == source['ancestorConfig']:
                assignment_configs[name] = local
            elif local == source['ancestorConfig'] or local == source['publishedConfig']:
                assignment_configs[name] = source['publishedConfig']

    def part_memberships(sections_key=None, config_key=None, *, headings_only=False):
        by_part, by_task = {}, {}
        snapshot_changes = catalog_changes if sections_key else changes
        for name, change in snapshot_changes.items():
            source = evidence.get(name, {})
            if sections_key and sections_key not in source:
                continue
            sections = source[sections_key] if sections_key else change['sections']
            config = configs.get(name, {})
            if headings_only:
                config = snapshot_graph_config(config, source)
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
    _, working_task_parts = part_memberships()
    _, ancestor_on_published = part_memberships('sections', 'ancestorConfig')
    _, local_on_published = part_memberships('sections')
    _, ancestor_on_local = part_memberships(config_key='ancestorConfig')
    _, published_on_local = part_memberships(config_key='publishedConfig')
    _, ancestor_headings = part_memberships('ancestorSections', headings_only=True)
    _, published_headings = part_memberships('sections', headings_only=True)
    _, local_headings = part_memberships(headings_only=True)

    # На каждом чеклисте сравниваем три настройки состава по одним номерам задач.
    def project_parts(before, working, published, headings):
        result = {}
        for name, placements in published.items():
            if name in assignment_configs:
                # Применим селекторы один раз после выбора физического раздела задачи.
                result[name] = headings[name].copy()
            else:
                result[name] = {n: working[name][n] if working[name][n] != before[name][n] else part
                                for n, part in placements.items()}
        return result

    effective_parts = project_parts(ancestor_on_published, local_on_published, published_task_parts, published_headings)
    projected_local = project_parts(ancestor_on_local, working_task_parts, published_on_local, local_headings)
    local_numbers = {name: {t['n'] for t in tasks if not t['obsolete']} for name, tasks in tasks_by_change.items()}
    merged_layouts = {}
    for name, change in catalog_changes.items():
        source = evidence.get(name, {})
        sections = source.get('mergedSections')
        if name not in planned_changes or name.endswith('-00-epic') or sections is None:
            continue
        if 'publishedConfig' in source and name not in assignment_configs:
            continue
        config = assignment_configs.get(name, configs.get(name, {}))
        merged_layouts[name] = infer_parts({**change, 'sections': sections}, config)

    assignment_error = None
    merged_task_parts = {}

    def assign_merged(name, config):
        sections = evidence[name]['mergedSections']
        numbers = dict.fromkeys(t['n'] for section in sections for t in section['items'])
        inferred = {part: dict.fromkeys(t['n'] for t in phase['items'])
                    for part, phase in merged_layouts[name].items()}
        return merged_assignments(name, numbers, inferred, config, validate=True)

    for name, numbers in local_numbers.items():
        if name in removed_changes:
            effective_parts.pop(name, None)
            continue
        placements = effective_parts.setdefault(name, {})
        ancestors = ancestor_headings.get(name, {})
        published = published_headings.get(name, {})
        for n in numbers:
            heading = local_headings[name][n]
            # Выбираем чеклист по переносу строки между разделами, независимо от селекторов.
            if n not in placements or (heading != published[n] and (n not in ancestors or heading != ancestors[n])):
                placements[n] = projected_local[name][n]
        if name in assignment_configs and not name.endswith('-00-epic'):
            config = assignment_configs[name]
            sections = evidence[name].get('mergedSections')
            if sections is None:
                # Без чистого слияния сохраняем приближение для проверки графа.
                inferred = {}
                for n, part in placements.items():
                    if part is not None:
                        inferred.setdefault(part, []).append(n)
                effective_parts[name] = merged_assignments(name, placements, inferred, config, validate=False)
                continue
            try:
                assigned = assign_merged(name, config)
            except ValueError as error:
                assignment_error = assignment_error or str(error)
            else:
                # Для графа сохраняем связи опубликованных задач до слияния их удаления.
                merged_task_parts[name] = assigned
                effective_parts[name] = published_task_parts.get(name, {}) | assigned

    for name in sorted(published_only.keys() & planned_changes):
        effective_parts[name] = published_task_parts.get(name, {})
        if name in merged_layouts:
            try:
                assigned = assign_merged(name, assignment_configs.get(name, {}))
            except ValueError as error:
                assignment_error = assignment_error or str(error)
            else:
                merged_task_parts[name] = assigned
                effective_parts[name] = assigned

    def snapshot_name(short):
        if short in planned_changes or short in removed_changes:
            return short
        for names in (planned_changes, removed_changes):
            matches = [name for name in names if name.startswith(short + '-')]
            if matches:
                return matches[0] if len(matches) == 1 else short
        return short

    def archive_targets(config, name):
        return {snapshot_name(ref) for ref in start_archives(config, name)}

    def start_prerequisites(name, use_master):
        config = configs.get(name, {})
        source = evidence.get(name, {})
        if use_master:
            return archive_targets(source.get('publishedConfig', config), name)
        if 'mergedConfig' in source:
            return archive_targets(source['mergedConfig'], name)
        local = archive_targets(config, name)
        if 'publishedConfig' not in source:
            return local
        before = archive_targets(source['ancestorConfig'], name)
        current = archive_targets(source['publishedConfig'], name)
        return (local - (before - current)) | (current - before)

    def missing_selector(selectors, numbers):
        return next((s for s in selectors if not any(matches_selector(n, s) for n in numbers)), None)

    def merged_after_error():
        for name, owners in merged_task_parts.items():
            config = assignment_configs.get(name, {})
            scopes = [(None, config.get('after', ()))]
            scopes.extend((part, config.get('parts', {}).get(part, {}).get('after', ()))
                          for part in merged_layouts[name])
            for part, rules in scopes:
                numbers = [n for n, owner in owners.items() if part is None or owner == part]
                location = name if part is None else f'{name}, веха {part}'
                for raw in rules:
                    rule = condition_spec(raw)
                    selector = missing_selector(rule.get('for') or (), numbers)
                    if selector is not None:
                        return f'{location}: after.for {selector!r} не соответствует задачам итогового чеклиста.'
                    short, _, phase = rule.get('ref', name).partition('#')
                    target = snapshot_name(short)
                    if target in removed_changes:
                        return f'Change {target} снят, но остался в условии after ({location}).'
                    if phase:
                        if target in merged_layouts and phase not in merged_layouts[target]:
                            return f'Неизвестная веха {target}#{phase} в условии after ({location}).'
                        continue
                    if target not in merged_task_parts or 'tasks' not in rule:
                        continue
                    target_numbers = set(merged_task_parts[target])
                    if not rule.get('step'):
                        # Для прямой ссылки на задачу актуальный master тоже является источником.
                        target_numbers.update(n for _, n in master_task_keys.get(target, ()))
                    selector = missing_selector(rule['tasks'], target_numbers)
                    if selector is not None:
                        return f'{location}: after.tasks {selector!r} не соответствует задачам {target}.'
        return None

    assignment_error = assignment_error or merged_after_error()
    if assignment_error:
        version_wait = assignment_error

    def after_targets(name, rule):
        short, _, part = rule.get('ref', name).partition('#')
        target = snapshot_name(short)
        step = rule.get('step')
        if part or 'tasks' not in rule:
            yield (f'{target}#{part}' if part else target, step, None)
            return
        # Для всех трёх редакций раскрываем селекторы на общем наборе номеров.
        # Разбиение списка на несколько правил сохраняет те же рёбра.
        numbers = effective_parts.get(target, {})
        for selector in rule['tasks']:
            matches = [n for n in numbers if matches_selector(n, selector)]
            for n in matches or [selector]:
                yield target, step, n

    def required_after(name, config, part, task):
        scopes = {'change': config.get('after', ()),
                  'milestone': config.get('parts', {}).get(part, {}).get('after', ())}
        result = set()
        for scope, rules in scopes.items():
            for raw in rules:
                rule = condition_spec(raw)
                if rule.get('optional'):
                    continue
                if rule.get('for') and not any(matches_selector(task, s) for s in rule['for']):
                    continue
                result.update((scope, edge) for edge in after_targets(name, rule))
        return result

    def effective_after_keys(name, part, task):
        if part is None:
            return set()
        source = evidence.get(name, {})
        if 'mergedConfig' in source:
            return {edge for _, edge in required_after(name, source['mergedConfig'], part, task)}
        # Если Git не дал однозначного результата, сравниваем связи по номерам задач.
        placed = required_after(name, configs.get(name, {}), part, task)
        if 'publishedConfig' in source:
            before = required_after(name, source['ancestorConfig'], part, task)
            current = required_after(name, source['publishedConfig'], part, task)
            # Одинаковое условие может одновременно действовать на уровне change и вехи.
            placed = (placed - (before - current)) | (current - before)
        return {edge for _, edge in placed}

    config_waits = {}
    selection_waits = set()
    sequence_waits = set()
    sequence_steps = {node for node in master_vertices if node.partition('#')[0] in published_only
                      and node.partition('#')[0] in sequential}
    for name in sequential:
        for part in master_parts.get(name, {}).values():
            sequence_steps.update(f'{name}#{step}' for step in step_ids(part.get('prSteps', ())))
    for name, change in changes.items():
        if name.endswith('-00-epic'):
            continue
        tasks = tasks_by_change[name]
        config = configs.get(name, {})
        source = evidence.get(name, {})
        parts = infer_parts(change, config)
        known_numbers = effective_parts.get(name, {})
        assigned = set()
        change['milestones'] = []
        for number, inferred in sorted(parts.items(), key=lambda p: int(p[0])):
            explicit = config.get('parts', {}).get(number, {})
            selected = (select(tasks, explicit['tasks'], known_numbers=known_numbers)
                        if 'tasks' in explicit else inferred['items'])
            ids = [t['n'] for t in selected]
            config_waits[(name, number)] = []
            for task in selected:
                if task['obsolete']:
                    continue
                n = task['n']
                working = {edge for _, edge in required_after(name, config, number, n)}
                if working != effective_after_keys(name, effective_parts.get(name, {}).get(n), n):
                    config_waits[(name, number)].append(n)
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
            if explicit.get('tasks') and not any(not task['obsolete'] for task in selected):
                published_tasks = sorted(n for n, phase in known_numbers.items() if phase == number
                                         and any(matches_selector(n, selector) for selector in explicit['tasks']))
                if published_tasks:
                    change['milestones'][-1]['publishedTasks'] = published_tasks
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
        if name in merged_task_parts:
            assignments = merged_task_parts[name]
            pending.difference_update(assignments)
            pending.update(number for _, number in remote if assignments.get(number) == part)
        if external and 'publishedConfig' in evidence.get(name, {}):
            published_scope = published_parts.get(name, {}).get(part, ())
            pending.update(number for _, number in remote if number in published_scope)
        return pending - {t['n'] for t in picked}

    def published_checklist_done(node):
        name, _, step = node.partition('#')
        if not step:
            return name in planned_changes and archive_done(name)
        confirmed = evidence.get(name, {}).get('tasks', ())
        return any(key[0] == node for key in confirmed) and not any(
            key[0] == node for key in master_pending.get(name, ()))

    def local_step_tasks(node):
        name = node.partition('#')[0]
        return [t for t in tasks_by_change.get(name, ()) if t.get('vertex') == node and not t['obsolete']]

    def pr_checklist_done(node):
        return published_checklist_done(node) and all(t['merged'] for t in local_step_tasks(node))

    def new_published_prerequisites(node):
        local = vertices.get(node, ())
        before = ancestor_vertices.get(node, ())
        return [ref for ref in master_vertices.get(node, ())
                if ref not in before and ref not in local]

    def is_acceptance(node):
        return bool(node and node.partition('#')[2].startswith('accept-'))

    def acceptance_scope_ready(node):
        name, _, step = node.partition('#')
        phase = (name, step.removeprefix('accept-'))
        return phase not in selection_waits and phase not in sequence_waits and not config_waits.get(phase)

    def sequential_prefix_done(node, use_master):
        if node not in sequence_steps:
            return True
        visited = {node}
        remaining = [node]
        while remaining:
            current = remaining.pop()
            for ref in step_prerequisites(current, use_master):
                if ref not in sequence_steps or ref in visited:
                    continue
                if not pr_checklist_done(ref):
                    return False
                visited.add(ref)
                remaining.append(ref)
        return True

    def step_prerequisites(node, use_master):
        name, _, step = node.partition('#')
        if step == 'start':
            return start_prerequisites(name, use_master)
        if use_master or node not in vertices:
            return master_vertices.get(node, ())
        return dict.fromkeys((*vertices[node], *new_published_prerequisites(node)))

    ready_snapshots = set()

    def step_prerequisites_done(node, own, chain, *, require_published, use_master):
        if node in chain:
            return False
        require_published = require_published or node.partition('#')[0] != own

        def snapshot_done(published, path):
            key = (node, own, require_published, published)
            if key in ready_snapshots:
                return True
            if not sequential_prefix_done(node, published):
                return False
            next_chain = (*path, node)
            done = all(published_step_done(ref, own, next_chain,
                                           require_published=require_published, use_master=published)
                       for ref in step_prerequisites(node, published)
                       if node not in sequence_steps or ref not in sequence_steps)
            # Не сохраняем отказы: результат может зависеть от активного пути обхода.
            if done:
                ready_snapshots.add(key)
            return done

        # Порядок в рабочей ветке может отличаться от опубликованного. Общий обход
        # создал бы цикл из рёбер двух допустимых последовательностей.
        return snapshot_done(use_master, chain) and (
            use_master or not require_published or snapshot_done(True, ()))

    def acceptance_prerequisites_done(node, own, chain=(), *, require_published=False, use_master=False):
        return acceptance_scope_ready(node) and step_prerequisites_done(
            node, own, chain, require_published=require_published, use_master=use_master)

    def acceptance_done(node, own, chain, *, require_published=False, use_master=False):
        if node in chain:
            return False
        name = node.partition('#')[0]
        require_published = require_published or name != own
        picked = local_step_tasks(node)
        if picked and not require_published:
            local = {task_key(t) for t in picked}
            done = all(task_done(t) for t in picked) and not any(
                key[0] == node and key not in local for key in master_pending.get(name, ()))
        else:
            # При замене всех строк прежние записи устаревают. Актуальный
            # чеклист тогда проверяем по master, как и при отсутствии локальной вехи.
            done = published_checklist_done(node) and all(t['merged'] for t in picked)
        return done and acceptance_prerequisites_done(node, own, chain, require_published=require_published,
                                                       use_master=use_master)

    def published_step_done(node, own, chain=(), *, require_published=False, use_master=False):
        if is_acceptance(node):
            return acceptance_done(node, own, chain, require_published=require_published, use_master=use_master)
        if node in chain:
            return False
        step = node.partition('#')[2]
        if not step:
            return published_checklist_done(node)
        return (step == 'start' or pr_checklist_done(node)) and step_prerequisites_done(
            node, own, chain, require_published=require_published, use_master=use_master)

    def pending_published_prerequisites(node, own, acceptance_chain=()):
        refs = dict.fromkeys(new_published_prerequisites(node))
        refs.update(dict.fromkeys(ref for ref in vertices.get(node, ())
                                  if ref in published_targets and ref not in vertices))

        return [ref for ref in refs if not published_step_done(ref, own, acceptance_chain)]

    def step_done(node, own, acceptance_chain=()):
        if node in acceptance_chain:
            return False
        name, _, step = node.partition('#')
        if not step:
            return archive_done(name)
        if step == 'start':
            return published_step_done(node, own, acceptance_chain)
        if is_acceptance(node):
            return acceptance_done(node, own, acceptance_chain)
        if node not in vertices and node in master_vertices:
            return published_step_done(node, own, acceptance_chain)
        if pending_published_prerequisites(node, own, (*acceptance_chain, node)):
            return False
        return published_step_done(node, own, acceptance_chain)

    def selected_prerequisites_ready(node, own):
        if is_acceptance(node):
            return acceptance_prerequisites_done(node, own)
        # Селектор задач не требует весь последовательный префикс PR.
        if node in sequence_steps:
            return published_step_done(f"{node.partition('#')[0]}#start", own)
        if node not in master_vertices:
            return True
        return step_prerequisites_done(node, own, (), require_published=False, use_master=False)

    def selector_done(picked, target, own):
        if master is None:
            return all(task_done(t) for t in picked)
        for task in picked:
            node = task.get('vertex')
            if target == own and node in vertices and is_acceptance(node):
                if not step_done(node, own):
                    return False
            elif not task['merged']:
                return False
            elif not selected_prerequisites_ready(node, own):
                return False
        return True

    def selected_condition(target, selectors, own):
        local = tasks_by_change.get(target, ())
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
        done = (bool(picked or remote) and not pending_remote and selector_done(picked, target, own)
                and all(selected_prerequisites_ready(node, own) for node, _ in remote_only)
                and task_archives_ready(target, labels, own))
        return picked, labels, sorted({n for _, n in pending_remote}), done

    def published_milestone_prerequisites_ready(target, numbers, own):
        nodes = {node for node, n in evidence.get(target, {}).get('tasks', ()) if n in numbers}
        return all(step_prerequisites_done(node, own, (), require_published=False, use_master=False)
                   if node in sequence_steps and not is_acceptance(node)
                   else selected_prerequisites_ready(node, own) for node in nodes)

    def task_archives_ready(target, numbers, own):
        placements = effective_parts.get(target, {})
        source = evidence.get(target, {})
        published = source.get('publishedConfig', {})
        for number in numbers:
            edges = effective_after_keys(target, placements.get(number), number)
            if target != own:
                part = published_task_parts.get(target, {}).get(number)
                if part is not None:
                    edges.update(edge for _, edge in required_after(target, published, part, number))
            if any(not published_checklist_done(ref) for ref, step, task in edges
                   if step is None and task is None and '#' not in ref):
                return False
        return True

    def published_milestone_status(target, number, own, numbers=None):
        published_numbers = published_parts.get(target, {}).get(number, set())
        if numbers is None:
            if target in merged_task_parts:
                numbers = {n for n, part in merged_task_parts[target].items() if part == number}
            else:
                numbers = published_numbers
        else:
            numbers = set(numbers)
        scope = numbers | published_numbers if target != own else numbers
        pending = sorted({n for _, n in master_pending.get(target, ()) if n in scope})
        confirmed = {n for _, n in evidence.get(target, {}).get('tasks', ())}
        done = (bool(numbers) and not pending and numbers <= confirmed
                and published_milestone_prerequisites_ready(target, scope, own)
                and task_archives_ready(target, scope, own))
        return done, pending

    def condition(raw, own):
        raw = condition_spec(raw)
        ref, _, number = raw.get('ref', own).partition('#')
        target_name = resolve(ref)
        published_target = target_name in published_only
        target_tasks = tasks_by_change.get(target_name, ())
        target_id = target_name + '#' + number if number else None
        part = (next((m for m in changes.get(target_name, {}).get('milestones', ()) if m['id'] == target_id), None)
                if number else None)
        published_phase = bool(number and part is None)
        pending_remote = []
        if published_phase:
            layout = merged_layouts.get(target_name, master_parts.get(target_name, {}))
            if number not in layout:
                raise ValueError(f'Неизвестная веха {target_id}')
            picked = []
            done, pending_remote = published_milestone_status(target_name, number, own)
            label = f'{target_name} / веха {number}: задачи выполнены'
        elif number:
            picked = [t for t in select(target_tasks, part['tasks']) if not t['obsolete']]
            pending_remote = sorted(extra_pending(target_name, number, picked, external=target_name != own))
            phase = (target_name, number)
            if not picked and (part['tasks'] or part.get('publishedTasks')):
                # Веха может иметь только опубликованные строки. Явно пустой селектор сюда не попадает.
                done, pending_remote = published_milestone_status(target_name, number, own, part.get('publishedTasks'))
            else:
                done = bool(picked) and not pending_remote and selector_done(picked, target_name, own)
            done = done and phase not in selection_waits and phase not in sequence_waits and not config_waits[phase]
            if done and picked:
                scope = {t['n'] for t in picked} | {
                    n for n, owner in merged_task_parts.get(target_name, {}).items() if owner == number
                }
                if target_name != own:
                    scope.update(published_parts.get(target_name, {}).get(number, ()))
                done = (published_milestone_prerequisites_ready(target_name, scope, own)
                        and task_archives_ready(target_name, scope, own))
            label = f'{target_name} / {part["label"]}: задачи выполнены'
        elif 'tasks' in raw:
            step = raw.get('step')
            if step and step in vertices:
                picked = select(target_tasks, raw['tasks'])
                done = step_done(step, own)
                labels = [t['n'] for t in picked if not t['obsolete']]
            else:
                picked, labels, pending_remote, done = selected_condition(target_name, raw['tasks'], own)
                if step:
                    done = done and published_step_done(step, own)
            label = f'{target_name}: задачи ' + (', '.join(labels) or 'сверьте состав в origin/master')
        else:
            picked = []
            done = archive_done(target_name)
            label = (f'{target_name}: архив и отметка зонтика в master'
                     if master is not None else f'{target_name}: change архивирован')
        visible = sorted((t for t in picked if not t['obsolete']), key=lambda t: t['merged'])
        source = evidence.get(target_name, {}).get('publishedPath') if published_target or published_phase else None
        source = source or changes[target_name]['path'] + '/tasks.md'
        return {
            'change': target_name, 'target': None if published_phase else target_id, 'tasks': [t['n'] for t in visible],
            'explicitTasks': bool(number) or 'tasks' in raw,
            'unseenTasks': pending_remote,
            'label': raw.get('label', label), 'done': done, 'optional': raw.get('optional', False),
            'for': raw.get('for'), 'source': source,
        }

    def published_after_ready(name, numbers):
        placements = effective_parts.get(name, {})
        for number in numbers:
            for ref, step, task in effective_after_keys(name, placements.get(number), number):
                rule = {'ref': ref}
                if task is not None:
                    rule['tasks'] = [task]
                if step:
                    rule['step'] = step
                try:
                    if not condition(rule, name)['done']:
                        return False
                except ValueError:
                    # Неизвестная цель скрытого условия также не подтверждает завершение.
                    return False
        return True

    def work_outside_milestones_waits(name, visible_tasks):
        confirmed = set(evidence.get(name, {}).get('tasks', ()))
        checked = {task_key(t) for t in tasks_by_change[name] if not t['obsolete'] and task_checked(t)}
        outside_milestones = (confirmed | checked) - visible_tasks
        outside_milestones.update((node, n) for node, n in confirmed if node not in vertices)
        unseen_steps = {node for node, _ in outside_milestones
                        if node in vertices or node in master_vertices}
        if any(not published_step_done(node, name) for node in unseen_steps):
            return True
        unseen_tasks = {number for _, number in confirmed} - {number for _, number in visible_tasks}
        return not published_after_ready(name, unseen_tasks)

    def validate_for_selectors(name, rules, local_numbers, part=None):
        # При чистом слиянии селекторы уже проверены на итоговом чеклисте.
        if assignment_error or name in merged_task_parts:
            return
        known_numbers = local_numbers | {number for number, phase in effective_parts.get(name, {}).items()
                                         if part is None or phase == part}
        for rule in rules:
            missing = missing_selector(rule.get('for') or (), known_numbers)
            if missing is not None:
                raise ValueError(f'Не найдены задачи по условию {missing!r}')

    dependency_changes = {node.partition('#')[0] for node in vertices.keys() | master_vertices.keys()}
    for name, change in changes.items():
        if 'milestones' not in change:
            continue
        start_ready = name not in dependency_changes or published_step_done(f'{name}#start', name)
        config = configs.get(name, {})
        tasks = tasks_by_change[name]
        placements = merged_task_parts.get(name, effective_parts.get(name, {}))
        published_numbers = published_task_parts.get(name, {})
        visible_tasks = set()
        shared = [condition_spec(raw) for raw in config.get('after', ())]
        validate_for_selectors(name, shared, {t['n'] for t in tasks})
        for part in change['milestones']:
            number = str(part['number'])
            settings = config.get('parts', {}).get(number, {})
            own_rules = [condition_spec(raw) for raw in settings.get('after', ())]
            validate_for_selectors(name, own_rules, set(part['tasks']), number)
            all_part_tasks = select(tasks, part['tasks'])
            part_tasks = [t for t in all_part_tasks if not t['obsolete']]
            visible_tasks.update(task_key(t) for t in part_tasks)
            conditions = []
            for rule in (*shared, *internal[name], *own_rules):
                selectors = rule.get('for')
                applies = [t['n'] for t in part_tasks if not selectors
                           or any(matches_selector(t['n'], selector) for selector in selectors)]
                if not applies:
                    continue
                c = condition(rule, name)
                if not c['optional'] and c['target'] == part['id']:
                    raise ValueError(f'Веха зависит от самой себя: {part["id"]}')
                c['applies'] = applies
                conditions.append(c)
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
            if assignment_error:
                part['versionWait'] = assignment_error
            elif sequence_wait:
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
                if refs := pending_published_prerequisites(task.get('vertex'), name):
                    blocked.add(task['n'])
                    part.setdefault('publishedWait', {})[task['n']] = refs
            part['startable'] = [n for n in pending if n not in blocked]
            active = settings.get('inProgress')
            active_step = isinstance(active, str) and any(
                t.get('vertex') == f'{name}#{active}' and t['n'] in part['startable']
                for t in part_tasks)
            published_tasks = part.get('publishedTasks')
            hidden_tasks = set(published_tasks) if published_tasks else (
                {n for n, owner in placements.items() if owner == number and n in published_numbers}
                - {t['n'] for t in part_tasks})
            hidden_ready = True
            if hidden_tasks:
                done, _ = published_milestone_status(name, number, name, hidden_tasks)
                hidden_ready = done and published_after_ready(name, hidden_tasks)
                if not hidden_ready and not pending:
                    part.setdefault('versionWait', 'В origin/master ещё не подтверждены задачи вехи или их условия.')
            if published_tasks:
                ready = start_ready and hidden_ready and not (assignment_error or config_wait or task_wait
                                                               or selection_wait or sequence_wait)
                part['state'] = 'done' if ready else 'waiting'
                if not ready:
                    part.setdefault('versionWait', 'В origin/master ещё не подтверждены задачи вехи или их условия.')
            elif not part_tasks:
                part['state'] = 'unknown'
            elif (start_ready and hidden_ready and not pending and not (config_wait or task_wait or selection_wait or sequence_wait)
                  and not part.get('publishedWait') and (name not in dependency_changes or not blocked)):
                part['state'] = 'done'
            elif version_wait or task_wait or selection_wait or sequence_wait or (not pending and not hidden_ready):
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
        if not version_wait and name in removed_changes:
            change['completionWait'] = 'Change снят с итогового плана.'
        elif not version_wait and (final in vertices or final in master_vertices) and not step_done(final, name):
            change['completionWait'] = 'Итоговая проверка или её предшественники ещё не подтверждены.'
        elif not version_wait and work_outside_milestones_waits(name, visible_tasks):
            change['completionWait'] = 'Есть неподтверждённые шаги или условия вне видимых вех.'

    # Проверка графа именно задач: зависимость на часть PR не блокирует весь PR.
    for name, change in changes.items():
        unassigned = {t['n'] for t in tasks_by_change[name] if not t.get('vertex')}
        for part in change.get('milestones', []):
            for c in part['conditions']:
                if c['optional']:
                    continue
                needs = c['tasks'] if c['explicitTasks'] else [t['n'] for t in tasks_by_change.get(c['change'], ())]
                for n in c['applies']:
                    # В старых чеклистах ручная отметка без вершины открывает всю веху.
                    key_task = (name, n)
                    manual_gate = not c['for'] and n in unassigned
                    refs = {(c['change'], other) for other in needs}
                    if manual_gate:
                        refs.discard(key_task)
                    graph.setdefault(key_task, set()).update(refs)
    check_cycles(graph)
    if assignment_error:
        return

    # Для проверки структуры берём все обязательные связи, включая выполненные.
    def structural_refs(rules):
        for ref, _, number in rules:
            target, _, part = ref.partition('#')
            if target not in effective_parts:
                continue
            if part:
                for n, owner in effective_parts[target].items():
                    if owner == part:
                        yield target, n
            elif number is not None:
                if number in effective_parts[target]:
                    yield target, number
            else:
                yield target

    if vertices or master_vertices or evidence:
        combined = {}
        for name, placements in effective_parts.items():
            for n, part in placements.items():
                rules = effective_after_keys(name, part, n)
                if rules:
                    combined[(name, n)] = set(structural_refs(rules))

        added = {node: new_published_prerequisites(node) for node in vertices.keys() | master_vertices.keys()}
        step_edges = {node: set(refs) | set(added[node]) for node, refs in vertices.items()}
        # Вершины, которых ещё нет в рабочей копии, тоже могут замыкать цикл.
        remote_steps = master_vertices.keys() - ancestor_vertices.keys()
        for name, keys in master_task_keys.items():
            for vertex, n in keys - ancestor_task_keys.get(name, set()):
                if n not in local_numbers.get(name, ()) and vertex in master_vertices:
                    remote_steps.add(vertex)
        remote_steps.update(ref for refs in added.values() for ref in refs if ref in master_vertices)
        remote_steps.update(ref for refs in vertices.values() for ref in refs if ref in master_vertices)
        remote_steps.difference_update(vertices)
        while remote_steps:
            node = remote_steps.pop()
            if node in step_edges:
                continue
            refs = set(master_vertices[node])
            step_edges[node] = refs
            remote_steps.update(ref for ref in refs if ref in master_vertices and ref not in step_edges)

        # Для чистого слияния берём весь граф change из итогового чеклиста.
        # Объединение рёбер отдельных версий могло вернуть удалённую вершину.
        merged_graphs = {name for name in planned_changes if not name.endswith('-00-epic')
                         and evidence.get(name, {}).get('mergedSections') is not None}
        step_edges = {node: refs for node, refs in step_edges.items()
                      if node.partition('#')[0] in planned_changes and node.partition('#')[0] not in merged_graphs}
        graph_error = None
        for name in sorted(merged_graphs):
            source = evidence[name]
            sections = source['mergedSections']
            config = snapshot_graph_config(configs.get(name, {}), source)
            task_steps = {t.get('vertex') for section in sections for t in section['items']}
            for node, refs in declared_vertices(name, sections, config):
                if node in step_edges or node.partition('#')[0] != name:
                    graph_error = f'Неверный или повторный идентификатор {node}'
                    break
                if node not in task_steps:
                    graph_error = f'У вершины {node} нет чеклиста'
                    break
                step_edges[node] = set(refs)
            if graph_error:
                break

        if pr_graph or step_edges:
            for name in sorted(planned_changes):
                node = f'{name}#start'
                refs = start_prerequisites(name, use_master=False)
                combined.setdefault(node, set()).update(refs & planned_changes)
                combined.setdefault(name, set()).add(node)
        known_vertices = step_edges.keys() | planned_changes | {f'{name}#start' for name in planned_changes}
        for node, refs in step_edges.items():
            for ref in sorted(refs - known_vertices):
                target = ref.partition('#')[0]
                if target in removed_changes or target in merged_graphs or (
                    target not in planned_changes and node.partition('#')[0] in merged_graphs
                ):
                    graph_error = graph_error or f'Неизвестный предшественник {node}: {ref}'
            combined.setdefault(node, set()).update(refs)
            combined.setdefault(node.partition('#')[0], set()).add(node)
        for name in sorted(planned_changes):
            # При чистом слиянии раздел итогового чеклиста задаёт единственную вершину
            # задачи. Для отсутствующих строк оставляем известные локальные и опубликованные связи.
            membership = {t['n']: t.get('vertex') for t in tasks_by_change.get(name, ()) if not t['obsolete']}
            for vertex, number in master_task_keys.get(name, ()):
                membership.setdefault(number, vertex)
            for section in evidence.get(name, {}).get('mergedSections', ()):
                membership.update((t['n'], t.get('vertex')) for t in section['items'])
            for number, vertex in membership.items():
                key = (name, number)
                combined.setdefault(name, set()).add(key)
                if vertex in step_edges:
                    combined[vertex].add(key)
                    combined.setdefault(key, set()).update(step_edges[vertex])
        try:
            if graph_error:
                raise ValueError(graph_error)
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
