"""Вехи PR и зависимости из задач OpenSpec с отметками поставки."""
import re

PR = re.compile(r'\bPR\s+(\d+)\b', re.I)


def select(tasks, selectors):
    selected = []
    for selector in selectors:
        found = [t for t in tasks if t['n'] == selector or
                 (not selector or selector.endswith('.')) and t['n'].startswith(selector)]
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
                'done': source['archived'] and all(t['done'] for t in source_tasks),
            }
    return graph


def task_done(task):
    return task['done'] or task.get('merged', False) or task.get('completedBy', {}).get('done', False)


def condition_spec(raw):
    return {'ref': raw} if isinstance(raw, str) else dict(raw)


def pr_dependencies(changes, configs, tasks_by_change, resolve):
    vertices = {}
    vertex_tasks = {}
    for name, change in changes.items():
        if name.endswith('-00-epic'):
            continue
        for section in change['sections']:
            declared = section.get('vertices', [])
            if configs.get(name, {}).get('sequentialSteps') and section.get('prSteps'):
                steps = [f'{name}#{heading.split()[1].rstrip(".")}' for heading in section['prSteps']]
                acceptance = f'{name}#accept-{section["title"].split(".", 1)[0]}'
                declared = [(steps[0], [])]
                declared.extend((current, [previous]) for previous, current in zip(steps, steps[1:]))
                declared.append((acceptance, steps))
            for node, deps in declared:
                if node in vertices or node.partition('#')[0] != name:
                    raise ValueError(f'Неверный или повторный идентификатор {node}')
                vertices[node] = deps
        for task in tasks_by_change[name]:
            if node := task.get('vertex'):
                vertex_tasks.setdefault(node, []).append(task['n'])

    conditions = {name: [] for name in changes}
    if not vertices:
        return conditions, vertices
    graph = dict(vertices)
    for name in changes:
        owned = [node for node in vertices if node.partition('#')[0] == name]
        # Условия отдельных задач и вех проверяются ниже в графе задач.
        start = []
        for raw in configs.get(name, {}).get('after', []):
            spec = condition_spec(raw)
            ref = spec.get('ref', name)
            if not (spec.get('optional') or spec.get('for') or 'tasks' in spec or '#' in ref):
                start.append(resolve(ref))
        graph[f'{name}#start'] = start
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
    return conditions, vertices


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
    internal, vertices = pr_dependencies(changes, configs, tasks_by_change, resolve)
    evidence = master if master is not None else {}
    for name, tasks in tasks_by_change.items():
        confirmed = evidence.get(name, {}).get('tasks', ())
        for task in tasks:
            task['merged'] = (task.get('vertex'), task['n']) in confirmed
    graph = attach_completions(changes, configs, tasks_by_change, resolve)
    for name, change in changes.items():
        if name.endswith('-00-epic'):
            continue
        tasks = tasks_by_change[name]
        config = configs.get(name, {})
        parts = {}
        for section in change['sections']:
            match = PR.search(section['title'])
            if not match and section.get('prSteps'):
                match = re.match(r'^(\d+)\.\s', section['title'])
            if not match or not section['items'] or re.search('Верификация|в каждом PR', section['title'], re.I):
                continue
            number = match[1]
            part = parts.setdefault(number, {'title': section['title'], 'tasks': [], 'prSteps': []})
            part['tasks'].extend(item['n'] for item in section['items'])
            part['prSteps'].extend(section.get('prSteps', []))
        if not parts:
            body = [item['n'] for section in change['sections']
                    if not re.search(r'Верификация|^0\.', section['title'], re.I)
                    for item in section['items']]
            number = str(config.get('fallbackPart', 1))
            parts[number] = {'title': change['title'], 'tasks': body or [t['n'] for t in tasks]}
        assigned = set()
        change['milestones'] = []
        for number, inferred in sorted(parts.items(), key=lambda p: int(p[0])):
            explicit = config.get('parts', {}).get(number, {})
            selected = select(tasks, explicit.get('tasks', inferred['tasks']))
            ids = [t['n'] for t in selected]
            if assigned.intersection(ids):
                raise ValueError(f'{name}: задача назначена нескольким PR')
            assigned.update(ids)
            title = explicit.get('title', inferred['title'])
            title = re.sub(r'^\d+\.\s*', '', title)
            title = re.sub(r'^PR\s+\d+\s*:\s*', '', title, flags=re.I)
            title = re.sub(r'\s*\(PR\s+\d+\)', '', title, flags=re.I)
            steps = inferred.get('prSteps', [])
            change['milestones'].append({
                'id': f'{name}#{number}', 'number': int(number), 'title': title,
                'label': f'Веха {number}' if steps else f'PR {number}', 'prSteps': steps,
                'tasks': ids, 'conditions': [], 'documented': name in configs,
                'note': explicit.get('note', ''),
            })
            if pull_request := explicit.get('pullRequest'):
                change['milestones'][-1]['pullRequest'] = pull_request
        change['commonTasks'] = [t['n'] for t in tasks if t['n'] not in assigned]

    def step_done(node, own):
        name, _, step = node.partition('#')
        if not step:
            return evidence.get(name, {}).get('archived', False)
        if step == 'start':
            return True
        picked = [t for t in tasks_by_change[name] if t.get('vertex') == node]
        if not picked:
            return False
        # Приёмку после слияния записывают в рабочей копии следующего PR.
        if name == own and step.startswith('accept-'):
            return all(task_done(t) for t in picked) and all(
                step_done(ref, own) for ref in vertices[node])
        return all(t['merged'] for t in picked)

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

    def condition(raw, own):
        raw = condition_spec(raw)
        ref, _, number = raw.get('ref', own).partition('#')
        target_name = resolve(ref)
        target = changes[target_name]
        target_tasks = tasks_by_change[target_name]
        target_id = target_name + '#' + number if number else None
        if number:
            part = next((m for m in target['milestones'] if m['id'] == target_id), None)
            if part is None:
                raise ValueError(f'Неизвестная веха {target_id}')
            picked = select(target_tasks, part['tasks'])
            done = selector_done(picked, target_name, own)
            label = f'{target_name} / {part["label"]}: задачи выполнены'
        elif 'tasks' in raw:
            picked = select(target_tasks, raw['tasks'])
            if step := raw.get('step'):
                done = step_done(step, own)
            else:
                done = selector_done(picked, target_name, own)
            label = f'{target_name}: задачи ' + ', '.join(t['n'] for t in picked)
        else:
            picked = []
            done = target['archived'] if master is None else evidence.get(target_name, {}).get('archived', False)
            label = f'{target_name}: change архивирован'
        return {
            'change': target_name, 'target': target_id, 'tasks': [t['n'] for t in picked],
            'label': raw.get('label', label), 'done': done, 'optional': raw.get('optional', False),
            'for': raw.get('for'), 'source': target['path'] + '/tasks.md',
        }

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
            for raw in shared + internal[name]:
                applies = [n for n in raw.get('for', []) if n in part['tasks']]
                if applies:
                    step_dependencies.append({**raw, 'for': applies})
                elif not raw.get('for'):
                    step_dependencies.append(raw)
            conditions = [condition(raw, name) for raw in
                          step_dependencies + settings.get('after', [])]
            part_tasks = select(tasks, part['tasks'])
            for c in conditions:
                if c['target'] == part['id']:
                    raise ValueError(f'Веха зависит от самой себя: {part["id"]}')
                c['applies'] = [t['n'] for t in select(part_tasks, c['for'])] if c['for'] else part['tasks']
            part['conditions'] = conditions
            pending = [t['n'] for t in part_tasks if not task_done(t)]
            if version_wait and pending:
                part['versionWait'] = version_wait
            blocked = {n for c in conditions if not c['done'] and not c['optional'] for n in c['applies']}
            blocked.update(t['n'] for t in part_tasks if 'completedBy' in t)
            part['startable'] = [n for n in pending if n not in blocked]
            active = settings.get('inProgress')
            active_step = isinstance(active, str) and any(
                t.get('vertex') == f'{name}#{active}' and t['n'] in part['startable']
                for t in part_tasks)
            if not part_tasks:
                part['state'] = 'unknown'
            elif not pending and (not internal[name] or not blocked):
                part['state'] = 'done'
            elif version_wait:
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

    # Проверка графа именно задач: зависимость на часть PR не блокирует весь PR.
    for name, change in changes.items():
        for part in change.get('milestones', []):
            for c in part['conditions']:
                if c['optional']:
                    continue
                needs = c['tasks'] or [t['n'] for t in tasks_by_change[c['change']]]
                for n in c['applies']:
                    graph.setdefault((name, n), set()).update(
                        (c['change'], other) for other in needs
                        if (name, n) != (c['change'], other))
    check_cycles(graph)


def check_cycles(graph):
    visiting, visited = set(), set()

    def walk(node):
        if node in visiting:
            raise ValueError(f'Циклическое условие старта: {node}')
        if node in visited:
            return
        visiting.add(node)
        for dependency in graph.get(node, []):
            walk(dependency)
        visiting.remove(node)
        visited.add(node)

    for node in graph:
        walk(node)
