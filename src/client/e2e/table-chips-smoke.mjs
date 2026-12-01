// Живой прогон ЧИПОВ ОТБОРА над таблицей модуля (задача G1d этапа 2, issue #1091, ТЗ CORE-33).
//
// ЗАЧЕМ ОН ЕСТЬ. Юнит-тесты проверяют правила чипов без экрана: что чип говорит и каким деревом он
// становится. Но два обещания задачи — про экран целиком, и выдумать их в юнит-тесте нельзя:
//   • «чип по колонке-перечислению не принимает произвольную строку» — значит, на экране у такой
//     колонки НЕТ поля, в которое строку можно набрать;
//   • «снятие чипа меняет запрос, а не только вид» — значит, после крестика к серверу уходит другой
//     запрос и приходят другие строки. Чип, исчезнувший с экрана при прежней выдаче, выглядел бы так
//     же — и был бы худшим из отказов: отбор действует, а его не видно.
//
// ⚠️ ДАННЫЕ ПРОГОН ГОТОВИТ СЕБЕ САМ: счёт с уникальным номером. Отбор по этому номеру обязан найти
// ровно его — на любой базе, сколько бы счетов в ней ни накопилось.
//
// ⚠️ Элементы ищутся ПО ВИДИМОМУ ТЕКСТУ и ролям, без служебных атрибутов.
//
// ПОДСКАЗКА СТРОЙКИ (UI-56, COST-20.1; change costs-filter-place-hints): поле значения у «Объекта» и
// «Раздела» подсказывает из справочника, опечатка помечена «нет в справочнике», замена её исправляет.
// Юнит-тесты держат правила; здесь — что перечень на экране собран из живого справочника и что
// исправленное условие уходит на сервер. Стройку с разделом прогон заводит себе сам — один раз, по имени.
//
// Требует поднятых фронта и бэка, посеянных данных и ВКЛЮЧЁННОГО модуля `costs`
// (`Modules__Enabled=id,costs`) — см. e2e/README.md.
//
// Запуск (Git Bash):  MSYS_NO_PATHCONV=1 node e2e/table-chips-smoke.mjs
// Код возврата: 0 — все проверки прошли, 1 — есть провал.

import { BASE, launchBrowser, login, createChecks, pickOption, listOptions } from './harness.mjs';

const browser = await launchBrowser();
const page = await browser.newPage({ viewport: { width: 1500, height: 1000 } });
page.on('pageerror', e => console.log('  ! ошибка страницы:', e.message));

const { check, summarize } = createChecks();
const stamp = Date.now().toString().slice(-7);
const number = `ЧИП-${stamp}`;

/** Запросы к таблице в порядке отправки: по ним и судим, изменился ли сам отбор. */
const requests = [];
page.on('request', r => { if (r.url().includes('/api/tables/costs.invoices')) requests.push(decodeURIComponent(r.url())); });
const lastRequest = () => requests[requests.length - 1] ?? '';
/** Ушло ли значение условия в последний запрос: пробелы адрес несёт плюсами, `decodeURIComponent` их не трогает. */
const sentValue = value => lastRequest().replace(/\+/g, ' ').includes(`"value":"${value}"`);

await login(page);

/** Запрос к приложению ТЕМ ЖЕ токеном, что у открытой страницы: прогон готовит себе данные. */
async function api(method, path, body) {
  return page.evaluate(async ([method, path, body]) => {
    const token = localStorage.getItem('access_token') ?? sessionStorage.getItem('access_token');
    const res = await fetch(`/api${path}`, {
      method,
      headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` },
      body: body === null ? undefined : JSON.stringify(body),
    });
    const text = await res.text();
    if (!res.ok) throw new Error(`${method} ${path} → ${res.status} ${text.slice(0, 200)}`);
    return text ? JSON.parse(text) : null;
  }, [method, path, body ?? null]);
}

try {
  await api('POST', '/costs/invoices', { requisites: { 'Номер': number, 'Назначение': 'Чипы отбора' } });
} catch (e) {
  console.error(`Счёт для прогона не завёлся: ${e.message}. Включён ли модуль costs у сервера `
    + '(Modules__Enabled=id,costs)? Без счёта проверять нечего, и зелёный прогон был бы отчётом о '
    + 'работе, которой не было.');
  await browser.close();
  process.exit(1);
}

const HINT_SITE = 'Подсказка прогона чипов';
const HINT_SECTION = '4 эт. прогона';
const hintSite = (await api('GET', '/constructions')).find(c => c.name === HINT_SITE)
  ?? await api('POST', '/constructions', { name: HINT_SITE });
if (!(await api('GET', '/costs/constructions')).find(c => c.id === hintSite.id)?.sections.some(s => s.name === HINT_SECTION))
  await api('POST', `/constructions/${hintSite.id}/sections`, { name: HINT_SECTION });

await page.goto(`${BASE}/tables/costs.invoices`, { waitUntil: 'networkidle' });

const chips = page.getByRole('group', { name: 'Условия отбора' });
const addChip = chips.getByRole('button', { name: 'условие', exact: true });
const editor = page.getByRole('dialog');
/** Строки таблицы с данными — без строки состояния «Отбор ничего не нашёл». */
const dataRows = () => page.locator('tbody tr').filter({ hasNot: page.locator('td[colspan]') });

/**
 * Дождаться, пока в таблице станет ровно столько строк. Именно ждать: пока идёт новый запрос, на
 * экране остаются прежние строки (приглушённые), и подсчёт «сразу после щелчка» считал бы их.
 */
async function rowsBecome(count, what) {
  try {
    await page.waitForFunction(
      n => [...document.querySelectorAll('tbody tr')].filter(r => !r.querySelector('td[colspan]')).length === n,
      count, { timeout: 8000 });
  } catch {
    throw new Error(`${what}: строк ${await dataRows().count()}, а обязано быть ${count}`);
  }
}

/** Дождаться, пока к таблице уйдёт запрос сверх уже отправленных. */
async function requestAfter(sent) {
  const deadline = Date.now() + 8000;
  while (requests.length === sent && Date.now() < deadline) await page.waitForTimeout(100);
  await page.waitForLoadState('networkidle');
}

async function checkDenseField(field, name) {
  const { height, fontSize } = await field.evaluate(el => ({
    height: el.getBoundingClientRect().height,
    fontSize: getComputedStyle(el).fontSize,
  }));
  if (height !== 40 || fontSize !== '14px')
    throw new Error(`${name}: высота ${height}px, текст ${fontSize}. Ожидалось 40px и 14px`);
}

async function checkFieldFocus(field) {
  const focused = await field.evaluate(async el => {
    const frame = el.parentElement.querySelector('fieldset');
    if (el !== document.activeElement || !frame) return false;
    const style = getComputedStyle(frame);
    if (style.borderTopWidth !== '2px') return false;
    await Promise.all(frame.getAnimations().map(animation => animation.finished));
    const probe = document.createElement('span');
    probe.style.color = 'var(--color-primary)';
    frame.append(probe);
    const primary = getComputedStyle(probe).color;
    probe.remove();
    return style.borderTopColor === primary;
  });
  if (!focused) throw new Error('поле в клавиатурном фокусе не получило рамку primary 2px');
}

try {
  await check('таблица счетов открыта, и над ней есть чем добавить условие', async () => {
    await page.getByRole('heading', { name: 'Счета на оплату' }).waitFor({ timeout: 10000 });
    await addChip.waitFor();
  });

  await check('у колонки-выбора значение — список её значений, поля для строки нет', async () => {
    await addChip.click();
    await pickOption(editor.getByLabel('Колонка'), 'Состояние оплаты');

    // Поля условия — Select (#1469): поле — кнопка с ролью combobox, пункты — в портале, пока список открыт.
    const value = editor.getByRole('combobox', { name: 'Значение' });
    const tag = await value.evaluate(el => el.tagName);
    if (tag !== 'BUTTON') throw new Error(`значение вводится элементом ${tag}, а не выбором из списка`);
    const { options } = await listOptions(value);
    const want = ['— значение —', 'Не оплачен', 'Оплачен'];
    if (JSON.stringify(options) !== JSON.stringify(want))
      throw new Error(`в списке ${JSON.stringify(options)}, а перечень колонки — ${JSON.stringify(want.slice(1))}`);
    // Ни одного поля, куда строку можно набрать, в окошке условия нет.
    const typed = await editor.locator('input:not([type=checkbox])').count();
    if (typed !== 0) throw new Error(`в окошке условия есть поле для набора строки (${typed})`);

    // «Содержит» у выбора не предлагается: это был бы набор строки под другим именем.
    const { options: operators } = await listOptions(editor.getByLabel('Оператор'));
    if (operators.some(o => o.includes('содержит')))
      throw new Error(`выбору предложен оператор текста: ${JSON.stringify(operators)}`);
    // Esc в списке закрыл список, а не окошко чипа (listOptions закрывает его так): окошко на месте.
    if (!(await editor.isVisible())) throw new Error('Esc в списке выбора закрыл окошко чипа');
    await page.keyboard.press('Escape');
  });

  await check('чип называет колонку, оператор и значение — и отбирает по ним на сервере', async () => {
    await addChip.click();
    await pickOption(editor.getByLabel('Колонка'), 'Номер счёта');
    await pickOption(editor.getByLabel('Оператор'), 'содержит');
    await editor.getByLabel('Значение').fill(number);
    await editor.getByRole('button', { name: 'Добавить' }).click();

    await chips.getByRole('button', { name: `Номер счёта содержит «${number}»`, exact: true }).waitFor();
    await rowsBecome(1, 'отбор по своему номеру');
    if (!lastRequest().includes(number)) throw new Error('условие чипа в запрос к таблице не попало');
  });

  await check('второй чип сужает отбор; пустая выдача названа отбором, а чипы остаются', async () => {
    await addChip.click();
    await pickOption(editor.getByLabel('Колонка'), 'Состояние оплаты');
    await pickOption(editor.getByLabel('Значение'), 'Оплачен');
    await editor.getByRole('button', { name: 'Добавить' }).click();

    await chips.getByRole('button', { name: 'Состояние оплаты: Оплачен', exact: true }).waitFor();
    // Только что заведённый счёт не оплачен — под вторым условием не остаётся ничего.
    await rowsBecome(0, 'под отбором «Оплачен»');
    await page.getByText('Отбор ничего не нашёл').waitFor({ timeout: 5000 });
    if ((await chips.getByRole('button', { name: /^Снять условие/ }).count()) !== 2)
      throw new Error('при пустой выдаче чипы пропали — объяснить пустоту стало нечем');
  });

  await check('снятие чипа меняет запрос, а не только вид', async () => {
    const before = requests.length;
    await chips.getByRole('button', { name: 'Снять условие «Состояние оплаты: Оплачен»' }).click();

    // Строки возвращаются — значит, ответ пришёл уже на другой отбор, а не чип пропал с экрана.
    await rowsBecome(1, 'после снятия второго чипа');
    // Запрос на прежний отбор мог и не уйти заново (ответ на него уже есть) — судим по строкам, а
    // по запросам проверяем обратное: НОВОГО запроса со снятым условием не было.
    if (requests.slice(before).some(r => r.includes('СостояниеОплаты')))
      throw new Error('снятое условие осталось в запросе: чип исчез, а отбор действует');
    if ((await chips.getByRole('button', { name: /^Снять условие/ }).count()) !== 1)
      throw new Error('вместе со снятым чипом пропал соседний');
  });

  await check('снят последний чип — отбора в запросе нет вовсе', async () => {
    const before = requests.length;
    await chips.getByRole('button', { name: /^Снять условие/ }).click();

    await page.waitForFunction(
      () => [...document.querySelectorAll('tbody tr')].filter(r => !r.querySelector('td[colspan]')).length > 1,
      null, { timeout: 8000 }).catch(() => { throw new Error('без отбора таблица не вернула остальные счета'); });
    if (requests.slice(before).some(r => r.includes('filter=')))
      throw new Error('после снятия последнего чипа ушёл запрос с отбором');
    if ((await chips.getByRole('button', { name: /^Снять условие/ }).count()) !== 0)
      throw new Error('чип остался на экране');
  });

  // Issue #1465: дата в отборе — поле маской языка, а не нативное; календарь — слой поверх окошка
  // чипа, и щелчок по нему окошко закрывать не вправе (для Radix это щелчок снаружи окошка).
  await check('«Дата счёта — между»: ранняя «по» тянет «с», выбор дня в календаре окошко не закрывает', async () => {
    const chipEditor = page.getByRole('dialog').filter({ has: page.getByLabel('Оператор') });
    await addChip.click();
    await pickOption(chipEditor.getByLabel('Колонка'), 'Дата счёта');
    await pickOption(chipEditor.getByLabel('Оператор'), 'между');
    if (await chipEditor.locator('input[type=date]').count()) throw new Error('у даты нативное поле');

    const bound = name => {
      const group = chipEditor.getByRole('group', { name, exact: true });
      return { group, day: group.getByRole('textbox', { name: 'день', exact: true }) };
    };
    const shown = ({ group }) => group.getByRole('textbox').evaluateAll(els => els.map(e => e.value).join('.'));
    const from = bound('Границы, с');
    const to = bound('Границы, по');
    await from.day.click();
    await page.keyboard.type('12102026');
    await to.day.click();
    // Пауза — уход из «с» фиксируется таймером, и набор в «по» не должен его опередить.
    await page.waitForTimeout(300);
    await page.keyboard.type('05102026');
    // Год → значок календаря «по» (ещё поле) → «Добавить»: поле оставлено.
    await page.keyboard.press('Tab');
    await page.keyboard.press('Tab');
    await page.waitForTimeout(300);
    if (await shown(from) !== '05.10.2026') throw new Error(`ранняя «по» не потянула «с»: «с» — ${await shown(from)}`);

    await to.group.getByRole('button', { name: 'Открыть календарь' }).click();
    const grid = page.locator('[data-radix-popper-content-wrapper]').getByRole('grid', { name: 'Календарь' });
    await grid.waitFor({ timeout: 5000 });
    await grid.getByRole('button', { name: '20', exact: true }).click();
    await grid.waitFor({ state: 'hidden', timeout: 5000 });
    await page.waitForTimeout(300);
    if (!(await chipEditor.isVisible())) throw new Error('выбор дня в календаре закрыл окошко условия');
    if (await shown(to) !== '20.10.2026') throw new Error(`выбранный день не встал в «по»: ${await shown(to)}`);

    const before = requests.length;
    await chipEditor.getByRole('button', { name: 'Добавить' }).click();
    const chip = 'Дата счёта: 05.10.2026 — 20.10.2026';
    await chips.getByRole('button', { name: chip, exact: true }).waitFor({ timeout: 5000 });
    await requestAfter(before);
    if (!lastRequest().includes('"values":["2026-10-05","2026-10-20"]'))
      throw new Error(`в запрос ушли не те границы: ${lastRequest()}`);
    await chips.getByRole('button', { name: `Снять условие «${chip}»` }).click();
    await chips.getByRole('button', { name: chip, exact: true }).waitFor({ state: 'hidden', timeout: 5000 });
  });

  // Ревью PR #1554: фиксация поля даты опаздывала к отправке окошка — Enter уносил период «наоборот»,
  // а «Добавить» сразу после набора — список без набранной даты.
  await check('Enter отправляет уже поправленный период, «Добавить» сразу после набора дату не теряет', async () => {
    const chipEditor = page.getByRole('dialog').filter({ has: page.getByLabel('Оператор') });
    const day = name => chipEditor.getByRole('group', { name, exact: true }).getByRole('textbox', { name: 'день', exact: true });
    const put = async (chip) => {
      await chips.getByRole('button', { name: chip, exact: true }).waitFor({ timeout: 5000 });
      await chips.getByRole('button', { name: `Снять условие «${chip}»` }).click();
      await chips.getByRole('button', { name: chip, exact: true }).waitFor({ state: 'hidden', timeout: 5000 });
    };

    await addChip.click();
    await pickOption(chipEditor.getByLabel('Колонка'), 'Дата счёта');
    await pickOption(chipEditor.getByLabel('Оператор'), 'между');
    await day('Границы, с').click();
    await page.keyboard.type('12102026');
    await day('Границы, по').click();
    await page.waitForTimeout(300);
    await page.keyboard.type('051026');
    await page.keyboard.press('Enter');
    await put('Дата счёта: 05.10.2026 — 05.10.2026');

    await addChip.click();
    await pickOption(chipEditor.getByLabel('Колонка'), 'Дата счёта');
    await pickOption(chipEditor.getByLabel('Оператор'), 'в списке');
    await day('Добавить значение').click();
    await page.keyboard.type('15102026');
    const submit = chipEditor.getByRole('button', { name: 'Добавить', exact: true }).last();
    await submit.click();
    // Уход из поля добавляет дату в список уже на нажатии кнопки — строка значений растёт, кнопка
    // съезжает, и отпускание приходится мимо неё. Набранное при этом не пропадает: оно в списке, окошко
    // открыто. Молча потерять его — вот провал.
    if (await chipEditor.isVisible()) {
      if (!(await chipEditor.getByRole('button', { name: 'Убрать «15.10.2026»' }).isVisible()))
        throw new Error('набранная дата не попала в список, а «Добавить» окошко не закрыла');
      await submit.click();
    }
    await put('Дата счёта: 15.10.2026');
  });

  for (const [width, colorScheme] of [[1500, 'light'], [390, 'dark']]) {
    await check(`«+ Объект»: плотное поле и список подсказки (${width}px, ${colorScheme})`, async () => {
      const { theme = null } = await api('GET', '/account/settings');
      try {
        await api('PUT', '/account/settings', { theme: colorScheme });
        await page.setViewportSize({ width, height: 1000 });
        await page.goto(`${BASE}/tables/costs.invoices/registry`, { waitUntil: 'networkidle' });
        await page.waitForFunction(theme => document.documentElement.dataset.theme === theme, colorScheme, { timeout: 5000 });
        const chipEditor = editor.filter({ has: page.getByLabel('Оператор') });
        await chips.getByRole('button', { name: 'Объект', exact: true }).click();
        const value = chipEditor.getByRole('combobox', { name: 'Значение' });
        await checkDenseField(value, 'Значение');
        const hasOutline = await value.evaluate(el => {
          const outline = el.parentElement.querySelector('fieldset');
          if (!outline) return false;
          const field = el.getBoundingClientRect();
          const border = outline.getBoundingClientRect();
          const css = getComputedStyle(outline);
          return field.x === border.x && field.y === border.y && field.width === border.width
            && field.height === border.height && css.visibility === 'visible'
            && ['Top', 'Right', 'Bottom', 'Left'].every(side => parseFloat(css[`border${side}Width`]) > 0);
        });
        if (!hasOutline) throw new Error('рамка поля не видна целиком');
        await checkDenseField(chipEditor.getByLabel('Колонка'), 'Колонка');
        const operator = chipEditor.getByLabel('Оператор');
        await checkDenseField(operator, 'Оператор');
        await operator.press('Tab');
        await checkFieldFocus(value);
        const before = requests.length;
        if (!(await chipEditor.getByRole('button', { name: 'Добавить', exact: true }).isDisabled()))
          throw new Error('пустое условие можно добавить');
        await value.press('Enter');
        if (!(await value.isVisible()) || requests.length !== before)
          throw new Error('Enter применил пустое условие');
        await value.fill('подсказка прог');
        const option = page.getByRole('option', { name: HINT_SITE, exact: true });
        await option.waitFor({ timeout: 5000 });
        await checkDenseField(value, 'Значение при открытом списке');
        const fieldBox = await value.boundingBox();
        const listBox = await page.getByRole('listbox').boundingBox();
        if (!fieldBox || !listBox || listBox.x < 0 || listBox.x + listBox.width > width
          || Math.abs(listBox.y - fieldBox.y - fieldBox.height - 4) > 1)
          throw new Error('список подсказки не помещается на экране или оторвался от поля');
        await option.click();
        await chipEditor.getByRole('button', { name: 'Добавить', exact: true }).click();
        const chip = chips.getByRole('button', { name: `Объект: «${HINT_SITE}»`, exact: true });
        await chip.press('Enter');
        await checkDenseField(chipEditor.getByRole('combobox', { name: 'Значение' }), 'Значение при правке чипа');
        await page.keyboard.press('Escape');
      } finally {
        await api('PUT', '/account/settings', { theme });
        await page.setViewportSize({ width: 1500, height: 1000 });
      }
    });
  }

  await check('«+ Объект» в реестре подсказывает стройку; опечатка помечена, замена её исправляет', async () => {
    await page.goto(`${BASE}/tables/costs.invoices/registry`, { waitUntil: 'networkidle' });
    const chipEditor = page.getByRole('dialog').filter({ has: page.getByLabel('Оператор') });
    await chips.getByRole('button', { name: 'Объект', exact: true }).click();
    const value = chipEditor.getByRole('combobox', { name: 'Значение' });

    await value.fill('подсказка прог');
    await page.getByRole('option', { name: HINT_SITE, exact: true }).waitFor({ timeout: 5000 })
      .catch(() => { throw new Error('набор не подсказал стройку из справочника'); });

    // Двойной пробел — опечатка, которую сервер не простит: «Подсказка  прогона чипов» ≠ «… прогона …».
    const typo = HINT_SITE.replace(' ', '  ');
    await value.fill(typo);
    const notice = chipEditor.getByText(`«${typo}» — нет в справочнике`);
    await notice.waitFor({ timeout: 5000 }).catch(() => { throw new Error('опечатка не помечена'); });
    await chipEditor.getByRole('button', { name: `Заменить на «${HINT_SITE}»` }).click();
    await notice.waitFor({ state: 'hidden', timeout: 5000 });
    if (await value.inputValue() !== HINT_SITE) throw new Error(`замена поставила «${await value.inputValue()}»`);

    const before = requests.length;
    await chipEditor.getByRole('button', { name: 'Добавить' }).click();
    const chip = `Объект: «${HINT_SITE}»`;
    await chips.getByRole('button', { name: chip, exact: true }).waitFor({ timeout: 5000 });
    await requestAfter(before);
    if (!sentValue(HINT_SITE)) throw new Error(`в запрос ушло не то значение: ${lastRequest()}`);
    if (await chips.getByLabel('нет в справочнике').count()) throw new Error('исправленный чип помечен');
    await chips.getByRole('button', { name: `Снять условие «${chip}»` }).click();
    await chips.getByRole('button', { name: chip, exact: true }).waitFor({ state: 'hidden', timeout: 5000 });
  });

  await check('«Раздел»: подсказка «стройка / раздел», голое название стройки — пояснение и «Без раздела»', async () => {
    const chipEditor = page.getByRole('dialog').filter({ has: page.getByLabel('Оператор') });
    await addChip.click();
    await pickOption(chipEditor.getByLabel('Колонка'), 'Раздел');
    const value = chipEditor.getByRole('combobox', { name: 'Значение' });

    await value.fill('4 эт. прог');
    await page.getByRole('option', { name: `${HINT_SITE} / ${HINT_SECTION}`, exact: true }).waitFor({ timeout: 5000 })
      .catch(() => { throw new Error('раздел не подсказан в виде «стройка / раздел»'); });

    await value.fill(HINT_SITE);
    // Список под набранным открыт (разделы стройки) — пометка ждёт, пока человек выберет; Tab его закрывает.
    await page.keyboard.press('Tab');
    await chipEditor.getByText(/это стройка, а не раздел/).waitFor({ timeout: 5000 })
      .catch(() => { throw new Error('голое название стройки в «Разделе» не пояснено'); });
    if (!(await chipEditor.getByRole('button', { name: 'Все разделы стройки' }).isVisible()))
      throw new Error('нет действия «Все разделы стройки»');
    await chipEditor.getByRole('button', { name: 'Без раздела', exact: true }).click();
    const none = `${HINT_SITE} / без раздела`;
    if (await value.inputValue() !== none) throw new Error(`«Без раздела» поставило «${await value.inputValue()}»`);

    const before = requests.length;
    await chipEditor.getByRole('button', { name: 'Добавить' }).click();
    const chip = `Раздел: «${none}»`;
    await chips.getByRole('button', { name: chip, exact: true }).waitFor({ timeout: 5000 });
    await requestAfter(before);
    if (!sentValue(none)) throw new Error(`в запрос ушло не то значение: ${lastRequest()}`);
    await chips.getByRole('button', { name: `Снять условие «${chip}»` }).click();
    await chips.getByRole('button', { name: chip, exact: true }).waitFor({ state: 'hidden', timeout: 5000 });
  });

  await check('в расширенном отборе текст, границы числа и ввод списка имеют высоту 40px', async () => {
    try {
      await chips.getByRole('button', { name: 'Расширенный' }).click();
      const dialog = page.getByRole('dialog');
      await dialog.getByRole('button', { name: 'Условие', exact: true }).click();
      await pickOption(dialog.getByLabel('Колонка'), 'Номер счёта');
      const text = dialog.getByRole('textbox', { name: 'Значение' });
      await checkDenseField(text, 'Текстовое значение');
      await dialog.getByLabel('Оператор').press('Tab');
      await checkFieldFocus(text);
      await pickOption(dialog.getByLabel('Колонка'), 'Сумма к оплате');
      await pickOption(dialog.getByLabel('Оператор'), 'между');
      await checkDenseField(dialog.getByRole('spinbutton', { name: 'от' }), 'Нижняя граница');
      await checkDenseField(dialog.getByRole('spinbutton', { name: 'до' }), 'Верхняя граница');
      await pickOption(dialog.getByLabel('Колонка'), 'Номер счёта');
      await pickOption(dialog.getByLabel('Оператор'), 'в списке');
      const value = dialog.getByRole('textbox', { name: 'Добавить значение' });
      await checkDenseField(value, 'Ввод значения списка');
      const fieldBox = await value.boundingBox();
      const buttonBox = await dialog.getByRole('button', { name: 'Добавить', exact: true }).boundingBox();
      if (!fieldBox || !buttonBox || fieldBox.x + fieldBox.width > buttonBox.x)
        throw new Error('поле перекрывает кнопку добавления в список');
    } finally {
      await page.goto(`${BASE}/tables/costs.invoices/registry`, { waitUntil: 'networkidle' });
    }
  });

  await check('отбор с «ИЛИ» назван сложным и чипами не подменён', async () => {
    await chips.getByRole('button', { name: 'Расширенный' }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByRole('button', { name: 'Условие', exact: true }).click();
    await dialog.getByRole('button', { name: 'Условие', exact: true }).click();
    await dialog.getByRole('button', { name: 'OR', exact: true }).click();
    await pickOption(dialog.getByLabel('Колонка').nth(0), 'Номер счёта');
    await dialog.getByLabel('Значение').nth(0).fill(number);
    await pickOption(dialog.getByLabel('Колонка').nth(1), 'Состояние оплаты');
    await pickOption(dialog.getByLabel('Значение').nth(1), 'Оплачен');
    const before = requests.length;
    await dialog.getByRole('button', { name: 'Применить' }).click();

    await chips.getByText('Отбор сложный: условий — 2').waitFor({ timeout: 5000 });
    if ((await chips.getByRole('button', { name: /^Снять условие/ }).count()) !== 0)
      throw new Error('отбор с «ИЛИ» показан чипами — ряд чипов читается как «И»');
    await requestAfter(before);
    if (!lastRequest().includes('"logic":"or"')) throw new Error('в запрос ушло не то дерево, что собрано в диалоге');
    // «Номер равен своему ИЛИ оплачен» — свой счёт находится, хотя он не оплачен. Именно «находится»,
    // а не «ровно он один»: оплаченные счета в общей базе прогонов заводит соседний набор (оплата
    // счёта, C5), и под «ИЛИ» они тоже обязаны быть в выдаче.
    await dataRows().filter({ hasText: number }).first().waitFor({ timeout: 8000 })
      .catch(() => { throw new Error('отбор с «ИЛИ»: своего неоплаченного счёта в выдаче нет'); });
  });

  // Поповер — слой истории на телефоне ([UI-96], docs/UI.md «Назад на телефоне»): системная «Назад»
  // закрывает окошко условия, как Esc, а страница и её адрес остаются. Юнит-тесты держат механизм в
  // jsdom; здесь — настоящая история браузера и роутер приложения. Последней: ширина меняется до конца.
  await check('на телефоне «Назад» закрывает окошко условия, страница и адрес остаются', async () => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${BASE}/tables/costs.invoices`, { waitUntil: 'networkidle' });
    await addChip.waitFor();
    const address = page.url();
    await addChip.click();
    await editor.getByLabel('Колонка').waitFor();
    // Системная «Назад» — шаг истории, а не клавиша: Esc закрыл бы окошко и без слоя.
    await page.evaluate(() => window.history.back());
    await editor.waitFor({ state: 'hidden', timeout: 5000 })
      .catch(() => { throw new Error('«Назад» не закрыла окошко условия'); });
    // Шаг истории доходит не сразу: даём ему время увести страницу, если слой его не поймал.
    await page.waitForTimeout(500);
    if (page.url() !== address) throw new Error(`«Назад» увела со страницы: ${page.url()}`);
    if (!(await addChip.isVisible())) throw new Error('после «Назад» таблицы с чипами нет на экране');
  });
} finally {
  await browser.close();
}

// Код возврата, а не process.exit(): тот обрывает недописанный stdout, и при перенаправлении
// вывода в файл последние строки итога теряются.
process.exitCode = summarize('Чипы отбора');
