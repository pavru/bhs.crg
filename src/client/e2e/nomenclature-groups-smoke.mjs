// Запуск с клиентом из этого checkout: SMOKE_BASE=http://127.0.0.1:5217 npm run test:e2e:nomenclature-groups
// Ответы API синтетические: роли, ошибки и гонка воспроизводятся без записи на стенд.
import assert from 'node:assert/strict';
import { BASE, createChecks, focusLandsOn, launchBrowser, placedBox } from './harness.mjs';
import { assertCatalogDraftSurvives, assertCatalogRefreshFailure } from './nomenclature-catalog-refresh.mjs';

const catalog = '/common-data';
const groupsUrl = '/api/nomenclature/groups';
const all = 'Все позиции';
const none = 'Без группы';
const cardName = 'Скоба монтажная';
const freshName = 'Шайба без группы';
const oldName = 'Архивная скоба';
const outsideName = 'Карточка вне семейства';
const north = 'Электромонтаж';
const south = 'Слаботочные системы';
const northPath = north + ' / Крепёж';
const southPath = south + ' / Крепёж';
const permissions = ['core.catalog.read', 'core.nomenclature.edit', 'core.catalog.edit', 'core.types.read'];
const token = 'e30.' + Buffer.from(JSON.stringify({ sub: 'smoke', email: 'smoke@test.local', displayName: 'Проверка' }))
  .toString('base64url') + '.fixture';

const makeGroup = (id, name, parentId, path) => ({ id, name, parentId, path, version: '4' });
const makeCard = (id, displayName, compositeTypeId = 'type', archived = false) => ({
  id, displayName, compositeTypeId, archived, data: { Маркировка: 'М16 · Тест' },
  version: '22', scope: 'System', scopeId: null, aliases: [],
});
const makeType = (id, name) => ({
  id, name, kind: 'Composite', code: id, parentId: null, module: 'core', isAbstract: false,
  schema: { fields: [{ key: 'Маркировка', type: 'string', title: 'Маркировка' }] },
});
const makeAssignment = (positionId, groupIds, ineligibility = null, version = '5') =>
  ({ positionId, groupIds, ineligibility, version });

async function fixture(browser, { width = 1440, readOnly = false, empty = false, missingRole = false } = {}) {
  const narrow = width < 768;
  const context = await browser.newContext({
    viewport: { width, height: narrow ? 844 : 900 }, hasTouch: narrow, isMobile: narrow,
  });
  const page = await context.newPage();
  page.setDefaultTimeout(9000);
  page.on('pageerror', error => console.error(error));
  page.on('console', message => { if (message.type() === 'error' && !message.text().startsWith('Failed to load resource')) console.error(message.text()); });
  const state = {
    writes: [], reads: [], faults: new Map(), delays: new Map(), unexpected: [],
    groups: empty ? [] : [
      makeGroup('north', north, null, [north]),
      makeGroup('fast', 'Крепёж', 'north', [north, 'Крепёж']),
      makeGroup('south', south, null, [south]),
      makeGroup('low', 'Крепёж', 'south', [south, 'Крепёж']),
      makeGroup('extra', 'Склад', null, ['Склад']),
    ],
    cards: empty ? [] : [
      makeCard('card', cardName), makeCard('fresh', freshName),
      makeCard('old', oldName, 'type', true), makeCard('outside', outsideName, 'other'),
    ],
    assignments: new Map([
      ['card', makeAssignment('card', ['fast', 'low'])],
      ['fresh', makeAssignment('fresh', [], null, '0')],
      ['old', makeAssignment('old', ['fast', 'low'], 'archived')],
      ['outside', makeAssignment('outside', ['fast', 'low'], 'outside-family')],
    ]),
  };
  const editor = readOnly ? null : 'default';
  const catalogType = (id, name) => ({
    id, code: id, name, kind: 'Composite', managed: false,
    editEditor: editor, deleteEditor: editor, archiveEditor: editor, unarchiveEditor: editor,
  });
  await page.addInitScript(value => localStorage.setItem('access_token', value), token);
  await page.route(url => url.origin === new URL(BASE).origin && url.pathname.startsWith('/api/'), async route => {
    const request = route.request();
    const { pathname, searchParams } = new URL(request.url());
    const method = request.method();
    const matchedGroup = pathname.match(/^\/api\/nomenclature\/groups\/([^/]+)$/);
    const matchedAssignment = pathname.match(/^\/api\/nomenclature\/([^/]+)\/groups$/);
    const respond = (json, status = 200) => route.fulfill({ json, status });
    if (method === 'GET') {
      state.reads.push(pathname + new URL(request.url()).search);
      if (state.delays.has(pathname)) await state.delays.get(pathname);
      if (state.faults.has(pathname)) return respond({ error: state.faults.get(pathname) }, 503);
    }

    if (method === 'PUT' && (matchedGroup || matchedAssignment)) {
      const body = request.postDataJSON();
      const version = request.headers()['if-match'];
      state.writes.push({ pathname, body, version });
      if (matchedAssignment) {
        const id = matchedAssignment[1];
        const current = state.assignments.get(id);
        if (version !== current.version) return respond({ code: 'stale-assignments', error: 'Назначения тем временем изменили.' }, 409);
        const updated = { ...current, groupIds: body.groupIds, version: String(Number(version) + 1) };
        state.assignments.set(id, updated);
        return respond(updated);
      }
      const group = state.groups.find(item => item.id === matchedGroup[1]);
      if (!group || version !== group.version) return respond({ code: 'stale-group', error: 'Группу тем временем изменили.' }, 409);
      const previous = group.name;
      group.name = body.name;
      group.version = String(Number(version) + 1);
      for (const item of state.groups) item.path = item.path.map(part => part === previous ? group.name : part);
      return respond(group);
    }

    switch (pathname) {
      case '/api/account/access': return respond({
        permissions: readOnly ? permissions.slice(0, 1) : permissions, modules: [{ code: 'core', available: true }],
        accounting: { currency: 'RUB' },
      });
      case '/api/auth/registration-open': return respond({ open: false });
      case '/api/account': return respond({ roles: [] });
      case '/api/account/settings': return respond({});
      case '/api/branding': return respond({ name: 'BHS.CRG' });
      case '/api/version': return respond({ version: '3.3.5' });
      case '/api/document-types': return readOnly
        ? respond({ error: 'Доступ к схемам закрыт.' }, 403)
        : respond([makeType('type', 'Материалы'), makeType('other', 'Дополнительные позиции')]);
      case '/api/common-data/system-catalog': return respond({
        entries: state.cards,
        types: [
          catalogType('type', 'Материалы'),
          catalogType('other', 'Дополнительные позиции'),
        ],
        createTypeIds: readOnly ? [] : ['type', 'other'],
        workTypeTypeIds: [], workTypeRootId: null,
        groups: [],
        trees: [],
        ...state.catalogProjection,
      });
      case '/api/common-data':
      case '/api/common-data/for-scope': return respond(state.cards);
      case groupsUrl + '/context': return respond(missingRole
        ? { status: 'role-unavailable', rootTypeId: null, types: [] }
        : { status: 'ready', rootTypeId: 'type', types: [{ id: 'type', name: 'Материалы' }] });
      case groupsUrl: return respond(state.groups);
      case groupsUrl + '/memberships': {
        const branch = searchParams.get('groupId');
        const selected = state.groups.find(item => item.id === branch);
        const allowed = selected ? state.groups.filter(item =>
          selected.path.every((part, depth) => item.path[depth] === part)).map(item => item.id) : [];
        return respond(state.cards.filter(({ id, compositeTypeId }) => compositeTypeId === 'type'
          && (branch ? state.assignments.get(id).groupIds.some(group => allowed.includes(group))
            : searchParams.get('ungrouped') === 'true' && state.assignments.get(id).groupIds.length === 0)).map(item => item.id));
      }
      default: {
        if (matchedAssignment) return respond(state.assignments.get(matchedAssignment[1]));
        const card = state.cards.find(item => pathname === '/api' + catalog + '/' + item.id);
        if (card && method === 'GET') return respond(card);
        if (method !== 'GET' || pathname.startsWith('/api/nomenclature')) state.unexpected.push(method + ' ' + pathname);
        // Запросы оболочки и необязательные данные общего редактора не участвуют в проверке.
        return respond([]);
      }
    }
  });
  return { context, page, state };
}

const button = (where, name) => where.getByRole('button', { name, exact: true });
const words = (where, name) => where.getByText(name, { exact: true });
const row = (page, name) => button(page, 'Редактировать «' + name + '»')
  .or(button(page, 'Просмотреть «' + name + '»'));
const dialog = (page, name) => page.getByRole('dialog', { name, exact: true });
const branchButton = (page, branch) => button(page, 'Ветка: ' + branch);
const assignmentSection = page => page.getByRole('region', { name: 'Группы BHS.CRG' });
const hidden = locator => locator.waitFor({ state: 'hidden' });
const visible = locator => locator.waitFor({ state: 'visible' });
const checkbox = (editor, name) => editor.getByRole('checkbox', { name, exact: true });

async function openAssignment(page, name, action = 'Изменить группы') {
  const opener = button(assignmentSection(page), action);
  await opener.press('Enter');
  const editor = dialog(page, 'Группы · ' + name);
  await focusLandsOn(editor, 'Фокус при открытии выбора');
  const search = editor.getByRole('textbox', { name: 'Поиск групп для назначения' });
  for (let tab = 0; tab < 4 && !await search.evaluate(input => input === document.activeElement); tab++) {
    await page.keyboard.press('Tab');
  }
  await focusLandsOn(search, 'Поиск доступен по Tab');
  return editor;
}

async function cancelAssignment(page, editor) {
  await button(editor, 'Отмена').press('Enter');
  const question = page.getByRole('alertdialog', { name: 'Закрыть без сохранения?' });
  await button(question, 'Закрыть').click();
  await hidden(editor);
}

async function directory(page) {
  await page.goto(BASE + catalog);
  try {
    await visible(page.getByRole('heading', { name: 'Системный каталог' }));
    await words(page.locator('aside'), 'Номенклатура').click();
  } catch (error) { throw new Error(await page.locator('body').innerText(), { cause: error }); }
  await visible(branchButton(page, all));
}

async function filter(page, current = all) {
  await branchButton(page, current).press('Enter');
  const sheet = dialog(page, 'Фильтр по ветке');
  await visible(sheet);
  return sheet;
}

async function choose(page, current, target) {
  const sheet = await filter(page, current);
  await button(sheet, target).press('Enter');
  await hidden(sheet);
}

async function checkEmpty(browser) {
  const { context, page, state } = await fixture(browser, { readOnly: true, empty: true, width: 390 });
  try {
    await directory(page);
    await visible(words(page, 'Каталог пуст'));
    await visible(words(page, 'В справочнике пока нет позиций.'));
    const sheet = await filter(page);
    const box = await placedBox(sheet);
    assert.ok(Math.abs(box.y + box.height - 844) < 3, 'Лист должен открываться снизу');
    await visible(words(sheet, 'Локальных групп пока нет.'));
    await visible(button(sheet, all));
    await button(sheet, none).press('Enter');
    await hidden(sheet);
    await visible(branchButton(page, none));
    await visible(words(page, 'Каталог пуст'));
    assert.ok(state.reads.some(url => url.includes('ungrouped=true') && url.includes('purpose=display')));
    assert.deepEqual(state.writes, []);
  } finally { await context.close(); }
}

async function checkUnavailable(browser) {
  const { context, page, state } = await fixture(browser, { readOnly: true, missingRole: true });
  try {
    await directory(page);
    await visible(words(page, 'Роль справочника номенклатуры не обеспечена.'));
    const sheet = await filter(page);
    await visible(button(sheet, north));
    await visible(button(sheet, all));
    await page.keyboard.press('Escape');
    await focusLandsOn(branchButton(page, all), 'Фокус после закрытия листа');
    assert.deepEqual(state.writes, []);
  } finally { await context.close(); }
}

async function checkLoadingAndErrors(browser) {
  const { context, page, state } = await fixture(browser, { readOnly: true });
  try {
    const delayed = Promise.withResolvers();
    state.delays.set(groupsUrl, delayed.promise);
    state.faults.set(groupsUrl, 'Тестовый отказ чтения дерева.');
    await directory(page);
    const sheet = await filter(page);
    await visible(words(sheet, 'Загрузка групп…'));
    assert.equal(await sheet.getByText('Локальных групп пока нет.').count(), 0);
    await visible(button(sheet, all));
    await visible(button(sheet, none));
    delayed.resolve();
    await visible(words(sheet.getByRole('alert'), 'Тестовый отказ чтения дерева.'));
    await visible(button(sheet, none));
    state.faults.delete(groupsUrl);
    await button(sheet, 'Повторить чтение').press('Enter');
    await visible(button(sheet, north));
    await button(sheet, none).press('Enter');
    await visible(row(page, freshName));
    assert.deepEqual(state.writes, []);
  } finally { await context.close(); }
}

async function checkFilterAndRename(browser) {
  const { context, page, state } = await fixture(browser);
  try {
    await directory(page);
    await visible(row(page, cardName));
    await visible(row(page, freshName));
    const sheet = await filter(page);
    const box = await placedBox(sheet);
    assert.ok(box.width < 600 && Math.abs(box.x + box.width - 1440) < 3, 'Лист должен открываться справа');
    await button(sheet, 'Раскрыть ' + north).press('Enter');
    await visible(words(sheet, northPath));
    const search = sheet.getByRole('textbox', { name: 'Поиск групп в дереве' });
    await search.fill('Слаботочные системы/Крепёж');
    await visible(words(sheet, southPath));
    assert.equal(await words(sheet, northPath).count(), 0);
    await words(sheet, southPath).locator('..').click();
    await visible(branchButton(page, southPath));
    await visible(row(page, cardName));
    await hidden(row(page, freshName));
    await choose(page, southPath, none);
    await visible(row(page, freshName));
    await hidden(row(page, cardName));
    await choose(page, none, all);
    await visible(row(page, cardName));
    await visible(row(page, freshName));
    await choose(page, all, north);
    await hidden(row(page, freshName));
    await visible(row(page, cardName));
    assert.equal(await row(page, cardName).count(), 1);
    assert.deepEqual(state.writes, []);

    await button(page, 'Управление группами').click();
    const management = dialog(page, 'Управление группами');
    await button(management, 'Изменить ' + north).click();
    const editor = dialog(page, 'Изменить группу');
    const name = editor.getByLabel('Название группы');
    assert.equal(await name.inputValue(), north);
    await name.fill('Монтаж');
    await button(editor, 'Отмена').click();
    await button(page.getByRole('alertdialog', { name: 'Закрыть без сохранения?' }), 'Продолжить редактирование').click();
    assert.equal(await name.inputValue(), 'Монтаж');
    await button(editor, 'Сохранить группу').click();
    await visible(button(management, 'Изменить Монтаж'));
    await page.keyboard.press('Escape');
    await focusLandsOn(button(page, 'Управление группами'), 'Фокус после выхода из дерева');
    await visible(branchButton(page, 'Монтаж'));
    await visible(row(page, cardName));
    await hidden(row(page, freshName));
    assert.deepEqual(state.writes, [{ pathname: groupsUrl + '/north', body: { name: 'Монтаж', parentId: null }, version: '4' }]);
  } finally { await context.close(); }
}

async function checkBranchError(browser) {
  const { context, page, state } = await fixture(browser, { readOnly: true });
  try {
    await directory(page);
    await visible(row(page, cardName));
    const memberships = groupsUrl + '/memberships';
    const delayed = Promise.withResolvers();
    state.delays.set(memberships, delayed.promise);
    state.faults.set(memberships, 'Тестовый отказ чтения состава ветки.');
    await choose(page, all, north);
    await visible(words(page, 'Загрузка ветки…'));
    assert.equal(await words(page, 'Ничего не найдено').count(), 0);
    delayed.resolve();
    await visible(words(page.getByRole('alert'), 'Тестовый отказ чтения состава ветки.'));
    assert.equal(await words(page, 'Ничего не найдено').count(), 0);
    state.faults.delete(memberships);
    await button(page, 'Повторить чтение ветки').click();
    await visible(row(page, cardName));
    await hidden(row(page, freshName));
    assert.deepEqual(state.writes, []);
  } finally { await context.close(); }
}

async function checkCatalogRefreshError(browser, scenario = assertCatalogRefreshFailure) {
  const { context, page, state } = await fixture(browser);
  try {
    await directory(page);
    await scenario(page, state, { cardName, parentName: north });
  } finally { await context.close(); }
}

async function checkReader(browser) {
  const { context, page, state } = await fixture(browser, { readOnly: true, width: 390 });
  try {
    await directory(page);
    await choose(page, all, north);
    await row(page, cardName).press('Enter');
    await visible(dialog(page, 'Карточка записи'));
    const section = assignmentSection(page);
    await visible(words(section, northPath));
    await visible(words(section, southPath));
    assert.equal(await button(section, 'Изменить группы').count(), 0);
    assert.ok(state.reads.includes('/api/common-data/system-catalog'));
    assert.ok(!state.reads.includes('/api/document-types'));
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'Горизонтальная прокрутка');
    assert.deepEqual(state.writes, []);
  } finally { await context.close(); }
}

async function checkAssignmentAndConflict(browser) {
  const { context, page, state } = await fixture(browser);
  try {
    await directory(page);
    await choose(page, all, north);
    await visible(row(page, cardName));
    await Promise.all([page.waitForResponse(response => response.url().includes('/memberships?groupId=south')),
      choose(page, north, south)]);
    await row(page, cardName).press('Enter');
    const form = dialog(page, 'Редактировать запись');
    const section = assignmentSection(page);
    await visible(words(section, northPath));
    await visible(words(section, southPath));
    const marking = form.getByLabel('Маркировка', { exact: true });
    await visible(marking);
    assert.equal(await marking.inputValue(), 'М16 · Тест');

    let editor = await openAssignment(page, cardName);
    assert.equal(await checkbox(editor, northPath).isChecked(), true);
    assert.equal(await checkbox(editor, southPath).isChecked(), true);
    await checkbox(editor, northPath).press('Space');
    const search = editor.getByRole('textbox', { name: 'Поиск групп для назначения' });
    await search.fill('Электромонтаж/Крепёж');
    assert.equal(await checkbox(editor, northPath).isChecked(), false);
    await hidden(checkbox(editor, southPath));
    await visible(words(editor, 'Выбрано групп: 1'));
    await search.fill('');
    assert.equal(await checkbox(editor, southPath).isChecked(), true);
    await cancelAssignment(page, editor);
    await focusLandsOn(button(section, 'Изменить группы'), 'Возврат фокуса в карточку после отмены');
    await visible(words(section, northPath));
    assert.deepEqual(state.writes, []);

    editor = await openAssignment(page, cardName);
    const assignmentPath = '/api/nomenclature/card/groups';
    const readsBeforeSave = state.reads.filter(url => url === assignmentPath).length;
    await checkbox(editor, northPath).press('Space');
    // Пока форма открыта, другой оператор сохранил набор с новой версией.
    state.assignments.set('card', makeAssignment('card', ['fast', 'low'], null, '6'));
    const save = button(editor, 'Сохранить назначения');
    await save.click();
    await visible(words(editor, 'Назначения тем временем изменили.'));
    assert.equal(await checkbox(editor, northPath).isChecked(), true);
    assert.equal(await checkbox(editor, southPath).isChecked(), true);
    assert.equal(await save.isDisabled(), true);
    assert.ok(state.reads.filter(url => url === assignmentPath).length > readsBeforeSave);
    await checkbox(editor, northPath).press('Space');
    await save.click();
    await hidden(editor);
    await visible(words(section, southPath));
    await hidden(words(section, northPath));
    assert.equal(await marking.inputValue(), 'М16 · Тест');
    assert.equal(state.cards.find(card => card.id === 'card').version, '22');

    await page.keyboard.press('Escape');
    await hidden(form);
    await visible(row(page, cardName));
    await choose(page, south, north);
    await hidden(row(page, cardName));
    await visible(words(page, 'Действующих записей нет.'));
    await visible(button(page, /^В архиве/));
    await choose(page, north, south);
    await visible(row(page, cardName));
    assert.deepEqual(state.writes, ['5', '6'].map(version => ({
      pathname: assignmentPath, body: { groupIds: ['low'] }, version,
    })));
    assert.deepEqual(state.unexpected, []);
  } finally { await context.close(); }
}

async function checkFirstAssignments(browser) {
  const { context, page, state } = await fixture(browser, { width: 390 });
  try {
    await directory(page);
    await row(page, freshName).press('Enter');
    const section = assignmentSection(page);
    await visible(words(section, none));
    const editor = await openAssignment(page, freshName);
    const search = editor.getByRole('textbox', { name: 'Поиск групп для назначения' });
    await search.fill('Крепёж');
    await checkbox(editor, northPath).press('Space');
    await page.keyboard.press('Tab');
    await focusLandsOn(checkbox(editor, southPath), 'Переход между одноимёнными группами');
    await page.keyboard.press('Space');
    await visible(words(editor, 'Выбрано групп: 2'));
    await button(editor, 'Сохранить назначения').click();
    await hidden(editor);
    await visible(words(section, northPath));
    await visible(words(section, southPath));
    assert.deepEqual(state.writes, [{ pathname: '/api/nomenclature/fresh/groups', body: { groupIds: ['fast', 'low'] }, version: '0' }]);
  } finally { await context.close(); }
}

async function checkOutsideAndArchived(browser) {
  const { context, page, state } = await fixture(browser, { width: 390 });
  try {
    await page.goto(BASE + catalog);
    await page.getByRole('button', { name: /^Дополнительные позиции/ }).and(page.locator('[aria-expanded]')).click();
    await row(page, outsideName).press('Enter');
    const form = dialog(page, 'Редактировать запись');
    const section = assignmentSection(page);
    await visible(words(section, 'Карточка вне семейства номенклатуры. Сохранённые назначения можно снять.'));
    await visible(words(section, northPath));
    await visible(words(section, southPath));
    let editor = await openAssignment(page, outsideName, 'Снять назначения');
    await visible(checkbox(editor, northPath));
    await visible(checkbox(editor, southPath));
    assert.equal(await editor.getByRole('checkbox').count(), 2);
    assert.equal(await checkbox(editor, 'Склад').count(), 0);
    await checkbox(editor, northPath).press('Space');
    await button(editor, 'Сохранить назначения').click();
    await hidden(editor);
    await visible(words(section, southPath));
    await hidden(words(section, northPath));
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'Горизонтальная прокрутка');
    await page.keyboard.press('Escape');
    await hidden(form);

    await words(page.locator('aside'), 'Номенклатура').click();
    await button(page, /^В архиве/).click();
    await row(page, oldName).press('Enter');
    await visible(words(section, 'Карточка в архиве. Сохранённые назначения можно снять.'));
    await visible(words(section, northPath));
    await visible(words(section, southPath));
    editor = await openAssignment(page, oldName, 'Снять назначения');
    assert.equal(await editor.getByRole('checkbox').count(), 2);
    assert.equal(await checkbox(editor, 'Склад').count(), 0);
    await checkbox(editor, southPath).press('Space');
    await button(editor, 'Сохранить назначения').click();
    await hidden(editor);
    await visible(words(section, northPath));
    await hidden(words(section, southPath));
    assert.deepEqual(state.writes, [
      { pathname: '/api/nomenclature/outside/groups', body: { groupIds: ['low'] }, version: '5' },
      { pathname: '/api/nomenclature/old/groups', body: { groupIds: ['fast'] }, version: '5' },
    ]);
    assert.deepEqual(state.unexpected, []);
  } finally { await context.close(); }
}

const browser = await launchBrowser();
const { check, summarize } = createChecks();
try {
  for (const [label, scenario] of [
    ['Пустой каталог и пустое дерево на узком экране', checkEmpty],
    ['Недоступная роль и возврат фокуса', checkUnavailable],
    ['Загрузка и отказ чтения дерева', checkLoadingAndErrors],
    ['Загрузка и повторное чтение состава ветки после отказа', checkBranchError],
    ['Отказ повторного чтения скрывает устаревшие строки и действия', checkCatalogRefreshError],
    ['Отказ фонового чтения сохраняет черновик группы', activeBrowser => checkCatalogRefreshError(activeBrowser, assertCatalogDraftSurvives)],
    ['Поиск и фильтрация, переименование активной ветки', checkFilterAndRename],
    ['Просмотр без схем типов и без права записи', checkReader],
    ['Два назначения, отмена, конфликт версии и независимое снятие', checkAssignmentAndConflict],
    ['Первое множественное назначение с клавиатуры на узком экране', checkFirstAssignments],
    ['Просмотр и снятие в архивной карточке и вне семейства на узком экране', checkOutsideAndArchived],
  ]) {
    await check(label, () => scenario(browser));
  }
} finally {
  await browser.close();
}
process.exitCode = summarize('Локальные группы номенклатуры');
