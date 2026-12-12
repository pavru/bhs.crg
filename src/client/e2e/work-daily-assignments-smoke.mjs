// Work-62: живой сценарий с Plan или без него. Нужен изолированный стенд со справочниками посева.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { BASE, EMAIL, PASSWORD, callApiOk, clearSession, createChecks, launchBrowser, login, pickOption } from './harness.mjs';

const suffix = randomUUID().slice(0, 7);
const workName = `Прокладка кабеля · ${suffix}`;
const secondWorkName = `Монтаж лотка · ${suffix}`;
const browser = await launchBrowser();
const page = await browser.newPage({ viewport: { width: 1440, height: 980 } });
const { check, summarize } = createChecks();
const api = (method, path, body) => callApiOk(page, method, path, body);
const open = path => page.goto(`${BASE}${path}`, { waitUntil: 'domcontentloaded' });
const dayAt = (iso, offset) => new Date(Date.parse(iso) + offset * 86_400_000).toISOString().slice(0, 10);

async function versioned(method, path, body, version) {
  const result = await page.evaluate(async ({ method, path, body, version }) => {
    const token = localStorage.getItem('access_token') ?? sessionStorage.getItem('access_token');
    const response = await fetch('/api' + path, { method,
      headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + token, 'If-Match': version },
      body: JSON.stringify(body) });
    return { status: response.status, text: await response.text() };
  }, { method, path, body, version });
  assert.ok(result.status < 400, `${path}: ${result.status} ${result.text}`);
}

async function seedSeat(label, role, kind, site, day) {
  const email = `work62-${role.toLowerCase()}-${kind ?? 'extra'}-${suffix}@bhs.local`;
  const displayName = `${label} Work-62 ${suffix}`;
  const user = await api('POST', '/users', { email, displayName, password: PASSWORD, roles: [role] });
  const employee = await api('POST', '/employees', {
    displayName, data: JSON.stringify({ ТабельныйНомер: `W62-${role}-${kind ?? 'extra'}-${suffix}` }),
  });
  await versioned('PUT', `/employees/${employee.id}/account`, { userId: user.id }, employee.version);
  if (kind) await api('POST', '/work/assignments', { employeeId: employee.id, constructionId: site.id, kind,
    dateFrom: dayAt(day, -1), dateTo: kind === 'manager' ? null : dayAt(day, 7) });
  return { id: employee.id, displayName, email };
}

async function seed() {
  const site = await api('POST', '/constructions', { name: `Стройка Work-62 ${suffix}` });
  const other = await api('POST', '/constructions', { name: `Чужая стройка Work-62 ${suffix}` });
  const { construction } = await api('GET', `/work/assignments?constructionId=${site.id}`);
  const day = construction.today;
  const manager = await seedSeat('Менеджер', 'ProjectManager', 'manager', site, day);
  const installer = await seedSeat('Монтажник', 'Installer', 'installer', site, day);
  const extraInstaller = await seedSeat('Разовый монтажник', 'Installer', null, site, day);
  const idle = await api('POST', '/employees', {
    displayName: `Свободный монтажник ${suffix}`, data: JSON.stringify({ ТабельныйНомер: `W62-empty-${suffix}` }),
  });
  await api('POST', '/work/assignments', { employeeId: idle.id, constructionId: site.id,
    kind: 'installer', dateFrom: day, dateTo: dayAt(day, 7) });

  const unitDirectory = (await api('GET', '/document-types')).find(type => type.code === 'ЕдиницаИзмерения');
  assert.ok(unitDirectory, 'Для прогона нужен справочник единиц из посева.');
  const unit = (await api('GET', `/common-data?purpose=choice&typeId=${unitDirectory.id}`)).find(item => item.displayName === 'м');
  assert.ok(unit, 'Для прогона нужна единица «м» из посева.');
  const makeType = (displayName, code) => api('POST', '/work-types', { displayName, data: JSON.stringify({
    Код: code, Наименование: displayName, ЕдиницаИзмерения: { $ref: 'catalog', entryId: unit.id, displayName: 'м' },
  }) });
  const mainType = await makeType(workName, `62.1-${suffix}`);
  const secondType = await makeType(secondWorkName, `62.2-${suffix}`);
  const access = await api('GET', '/account/access');
  const hasPlan = access.modules.some(module => module.code === 'plan' && module.available);
  let reserve;
  if (hasPlan) {
    const makeSchedule = label => api('POST', '/plan/schedules', { constructionId: site.id, creationKey: randomUUID(), name: label });
    await makeSchedule(`Первый график ${suffix}`);
    const schedule = await makeSchedule(`Рабочий график ${suffix}`);
    for (const type of [mainType, secondType]) {
      const work = await api('POST', `/plan/schedules/${schedule.id}/works`, {
        workTypeId: type.id, work: { start: dayAt(day, -1), end: dayAt(day, 7), volume: 80, employeeIds: [installer.id] },
      });
      if (type === mainType) reserve = work.id;
    }
  }
  return { site, other, manager, installer, extraInstaller, idle, day, unit, mainType, hasPlan, reserve };
}

try {
  await login(page, EMAIL, PASSWORD);
  const data = await seed();
  await clearSession(page);
  await login(page, data.manager.email, PASSWORD);
  const managerPath = `/work-daily-assignments?site=${data.site.id}&date=${dayAt(data.day, 1)}`;
  const selectEmployee = name => page.getByRole('button', { name: new RegExp(name) });
  await check('manager-does-not-open-a-foreign-site', async () => {
    await open(`/work-daily-assignments?site=${data.other.id}`);
    await page.getByText('Стройка недоступна для управления заданиями.').waitFor();
  });
  await check('manager-split-uses-available-width-and-keeps-one-main', async () => {
    await page.setViewportSize({ width: 900, height: 980 });
    await open(managerPath);
    const list = page.getByRole('navigation', { name: 'Сотрудники' });
    const details = page.getByRole('heading', { name: data.idle.displayName, exact: true });
    const back = page.getByRole('button', { name: 'К сотрудникам' });

    await selectEmployee(data.idle.displayName).click();
    await details.waitFor();
    await list.waitFor();
    assert.equal(await page.locator('main').count(), 1);
    assert.equal(await page.locator('h1').count(), 1);

    await page.setViewportSize({ width: 390, height: 844 });
    await open(managerPath);
    await list.waitFor();
    await page.getByRole('button', { name: 'Добавить работу' }).waitFor({ state: 'hidden' });
    await selectEmployee(data.idle.displayName).click();
    await details.waitFor();
    await list.waitFor({ state: 'hidden' });
    await back.click();
    await list.waitFor();
    await details.waitFor({ state: 'hidden' });
    assert.equal(await page.locator('h1').count(), 1);
  });
  await page.setViewportSize({ width: 1440, height: 980 });
  await check('manager-edits-the-assignment-for-tomorrow', async () => {
    await open(`/work-daily-assignments?site=${data.site.id}`);
    await page.getByRole('button', { name: 'Завтра', exact: true }).click();
    await page.waitForURL(url => url.searchParams.get('date') === dayAt(data.day, 1), { waitUntil: 'commit', timeout: 12_000 })
      .catch(async () => {
        const { items } = await api('GET', '/work/daily-assignments/sites');
        const current = items.find(item => item.id === data.site.id);
        throw new Error(`Ожидался день ${dayAt(data.day, 1)}, сегодня на стройке ${current?.today}, адрес ${page.url()}. ${(await page.locator('main').innerText()).slice(0, 360)}`);
      });
    await selectEmployee(data.idle.displayName).click();
    await page.getByText('На эту дату работ нет').waitFor();
    if (data.hasPlan) {
      await pickOption(page.getByRole('combobox', { name: 'Источник заданий' }), `Рабочий график ${suffix}`);
      await page.getByRole('button', { name: 'Сохранить источник' }).click();
      await selectEmployee(data.installer.displayName).click();
      await page.getByRole('button', { name: `Действия: ${secondWorkName}` }).click();
      await page.getByRole('menuitem', { name: 'Уточнить объём' }).click();
      const edit = page.getByRole('dialog', { name: 'Дневной объём' });
      await edit.getByRole('textbox', { name: /Дневной объём/ }).fill('15');
      await edit.getByRole('button', { name: 'Сохранить' }).click();
      await page.getByText(/На день: 15/).waitFor();
      await page.getByRole('button', { name: `Действия: ${secondWorkName}` }).click();
      await page.getByRole('menuitem', { name: 'Убрать на этот день' }).click();
      await page.getByText('Снято на дату').waitFor();
    } else {
      await page.getByText(/Plan выключен/).waitFor();
      await selectEmployee(data.installer.displayName).click();
      await page.getByRole('button', { name: 'Добавить работу' }).click();
      const dialog = page.getByRole('dialog', { name: 'Добавить работу' });
      await dialog.getByRole('textbox', { name: 'Поиск вида работы' }).fill(workName);
      await pickOption(dialog.getByRole('combobox', { name: 'Вид работы' }), workName);
      await dialog.getByRole('button', { name: 'Добавить', exact: true }).click();
      await page.getByText(workName, { exact: true }).waitFor();
      await page.getByText('На день: без объёма').waitFor();
    }
  });

  await page.setViewportSize({ width: 390, height: 844 });
  await clearSession(page);
  await login(page, data.installer.email, PASSWORD);
  await check('installer-only-sees-own-date-and-cannot-open-manager-link', async () => {
    await open(managerPath);
    await page.getByRole('heading', { name: 'Раздел «Дневные задания» недоступен' }).waitFor();
    await open(`/my-assignments?date=${dayAt(data.day, 1)}`);
    await page.getByRole('heading', { name: 'Мои задания' }).waitFor();
    await page.getByText(workName, { exact: true }).waitFor();
    assert.equal(await page.locator('main').count(), 1);
    assert.equal(await page.getByText(secondWorkName, { exact: true }).count(), 0);
    await page.getByRole('button', { name: 'Сегодня', exact: true }).click();
    await page.waitForURL(url => !url.searchParams.has('date'), { waitUntil: 'commit' });
  });

  if (data.hasPlan) {
    await page.setViewportSize({ width: 1440, height: 980 });
    await check('submitted-report-reserves-tomorrow-without-an-assignment-row', async () => {
      const own = (await api('GET', '/work/sites/mine')).items.find(site => site.id === data.site.id);
      const id = randomUUID();
      const draft = await api('POST', '/work/reports', {
        id, constructionId: data.site.id, date: own.suggested.date, shift: own.suggested.shift, hours: 8,
        lines: [{ id: randomUUID(), workTypeId: data.mainType.id, unitId: data.unit.id, volume: 80, assignmentScheduleWorkId: data.reserve }],
      });
      await versioned('POST', `/work/reports/${id}/submit`, { changeId: randomUUID() }, draft.version);
      await clearSession(page);
      await login(page, data.manager.email, PASSWORD);
      await open(managerPath);
      const balances = page.getByRole('region', { name: 'Объёмы по графику' });
      await balances.getByText('Объём на приёмке', { exact: true }).filter({ visible: true }).waitFor();
      const density = await balances.getByRole('table').evaluate(table => {
        const style = getComputedStyle(table);
        return ['--dt-head', '--dt-row'].map(name => style.getPropertyValue(name).trim());
      });
      assert.deepEqual(density, ['56px', '48px']);
      const personal = page.getByRole('region', { name: 'Задания монтажников' });
      await personal.getByText('Снято на дату').waitFor();
      assert.equal(await personal.getByText(workName, { exact: true }).count(), 0);
    });
  }
  await check('extra-assignment-web-cards-save-two-facts-in-one-shift', async () => {
    await page.setViewportSize({ width: 1440, height: 980 });
    await clearSession(page);
    await login(page, data.manager.email, PASSWORD);
    const date = data.day;
    await open(`/work-daily-assignments?site=${data.site.id}&date=${date}`);
    await page.getByRole('button', { name: 'Дополнительные задания', exact: true }).click();
    for (const work of [workName, secondWorkName]) {
      await page.getByRole('button', { name: 'Новое задание' }).click();
      await page.getByRole('textbox', { name: 'Поиск монтажника' }).fill(data.extraInstaller.displayName);
      await pickOption(page.getByRole('combobox', { name: 'Монтажник' }), `${data.extraInstaller.displayName} · без назначения`);
      await page.getByRole('textbox', { name: 'Поиск вида работы' }).fill(work);
      await pickOption(page.getByRole('combobox', { name: 'Вид работы' }), work);
      await page.getByRole('button', { name: 'Выдать задание' }).click();
      await page.getByRole('button', { name: `Действия: ${work}` }).waitFor();
    }
    await clearSession(page);
    await login(page, data.extraInstaller.email, PASSWORD);
    await page.setViewportSize({ width: 390, height: 844 });
    await open(`/my-assignments?date=${date}`);
    const scope = await api('GET', '/work/sites/mine');
    assert.ok(!scope.items.some(site => site.id === data.site.id));
    for (const [work, volume] of [[workName, '65'], [secondWorkName, '12']]) {
      const row = page.getByRole('heading', { name: work, exact: true }).locator('../..');
      await row.getByRole('button', { name: 'В отчёт' }).click();
      await row.getByRole('textbox', { name: 'Факт, м' }).fill(volume);
      await row.getByRole('textbox', { name: 'Часы за смену' }).fill('8');
      await row.getByRole('button', { name: 'Сохранить факт' }).click();
      await row.getByText('Отчёт сохранён.').waitFor();
      await row.getByRole('button', { name: 'Свернуть' }).click();
    }
    const result = await api('GET', `/work/daily-assignments/mine/site-report-context?site=${data.site.id}&date=${date}&shift=day`);
    assert.equal(result.restricted, true);
    assert.equal(result.report.hours, 8);
    assert.deepEqual(result.report.lines.map(line => line.volume), [65, 12]);
  });
} finally {
  await browser.close();
}
process.exitCode = summarize('Дневные задания Work-62');
