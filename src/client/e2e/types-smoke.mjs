// Smoke по редакторам типов и шаблонам (issue #858, порция 8).
//
// Порция вынесла из файлов-компонентов тринадцать функций и хуков: сводку типа поля, сборку
// списка выбираемых типов и его декодирование, реестр редакторов с диалогом-гардом, проверку
// Typst-блоков, превью вариантов перечисления, группировку версий шаблона. Перенос механический,
// и типы его стерегут; НЕ стережёт он одного — что импорт увёл к другому символу с подходящей
// сигнатурой. Такая ошибка не падает: экран показывает не то, оставаясь работоспособным.
//
// Ничего не сохраняет: правки делаются и бросаются вместе с браузером (диалог-гард отвечает
// «Не сохранять»).
//
// Требует поднятых фронта (:5173) и бэка (:5000). Учётка — админская (редакторы типов под
// AdminRoute).
//
// Запуск (Git Bash):  MSYS_NO_PATHCONV=1 node e2e/types-smoke.mjs
// Код возврата: 0 — все проверки прошли, 1 — есть провал.

import { BASE, launchBrowser, login, createChecks, settled, placedBox, focusLandsOn } from './harness.mjs';

const browser = await launchBrowser();
const page = await browser.newPage({ viewport: { width: 1500, height: 1100 } });
page.on('pageerror', e => console.log('  ! ошибка страницы:', e.message));
const { check, summarize } = createChecks();

await login(page);

/**
 * Ожидание ОТВЕТА сервера на конкретный запрос. Ставится ДО действия, которое этот запрос
 * посылает: `waitForResponse` слушает с момента вызова, и поставленное после щелчка оно ловило бы
 * уже следующий запрос, а не свой.
 *
 * ⚠️ Пауза вместо такого ожидания делает проверку не медленной, а ОБМАНЧИВОЙ: `reload()` сразу
 * после сохранения ОБРЫВАЕТ запрос — правка не доезжает до базы, а красное сообщение винит
 * продукт («смена владельца не пережила перезагрузку»). Так в CI упали две проверки из шести в
 * `invoices-smoke.mjs`, причём на мастере, где сохранение работает (разбор прогонов #1078); там
 * же и лечение — помощник `save()`, с которого списан этот.
 *
 * ⚠️ Ответ — ещё не экран: `waitForResponse` возвращается раньше, чем React перерисует страницу.
 * Где проверка читает текст, после ответа ждём ещё и состояние.
 */
function answerTo(method, urlRe, timeout = 15_000) {
  return page.waitForResponse(
    r => r.request().method() === method && urlRe.test(r.url()), { timeout });
}

/**
 * Дождаться ответа и НАЗВАТЬ отказ отказом: иначе он доедет до проверки как «на экране нет того,
 * что ожидалось», то есть будет выглядеть поломкой формы, а не отказом сервера с кодом.
 */
async function expectOk(answered, what) {
  const answer = await answered;
  if (!answer.ok()) throw new Error(`${what} отказало: ${answer.status()}`);
  return answer;
}

try {

// ── Типы документов: сводка типа поля на свёрнутых карточках ──────────────────
// Переход ждёт затихшую сеть, а не время: сводка типа поля собирается из ТРЁХ реестров
// (составные типы, типы полей, перечисления), каждый приходит своим запросом, и до их ответов
// колонка типов пуста. Раньше на это стояла пауза 1,5 с — поверх ожидания текста.
// АОСР открываем АДРЕСОМ, а не ждём, что он первый по имени и выберется сам: тип другого прогона,
// вставший в списке раньше («Акт подсказок…», issue #1533), ронял пять проверок ниже без поломки в коде.
// Один переход, а не два: каждая загрузка — запрос оформления, а его предел делят все прогоны работы CI.
const aosr = (await api('GET', '/document-types')).find(t => /^АОСР/.test(t.name));
await page.goto(`${BASE}/document-types${aosr ? `?type=${aosr.id}` : ''}`, { waitUntil: 'networkidle' });
// Ждём не время, а состояние: на холодном API первый запрос типов доходит позже 3,5 секунды, и
// проверка падала с «тип АОСР не открылся» — то есть красным без поломки. Трижды за сессию.
await page.waitForFunction(() => document.body.innerText.includes('ПАРАМЕТРЫ ТИПА'), null,
  { timeout: 30000 }).catch(() => {});

/**
 * `fieldTypeSummary` разбирает три случая: составной тип (имя из реестра составных), тип поля или
 * перечисление (имя из своего реестра) и базовый скаляр (подпись из TYPE_LABELS). Проверяем все три
 * сразу — увёл бы импорт в другую функцию, пропала бы вся колонка типов или в ней осталась бы
 * техническая строка вроде «complex».
 */
await check('field-summary-covers-three-kinds', async () => {
  const t = await page.locator('body').innerText();
  if (!aosr || !/АОСР/.test(t)) throw new Error('тип АОСР не открылся — проверять нечего');
  for (const [kind, sample] of [
    ['составной', 'Организация'],
    ['из реестра типов полей', 'Цело число'],
    ['базовый', 'Строка'],
  ]) {
    if (!t.includes(sample)) throw new Error(`нет сводки «${sample}» (${kind})`);
  }
  // Технические имена наружу не выходят: увидели бы их, если бы сводка перестала резолвить типы.
  if (/\bcomplex\b|\bprimitive\b/.test(t)) throw new Error('в сводке техническое имя типа вместо человеческого');
});

// ── Пикер типа поля: список собирает buildFieldTypeOptions ────────────────────
await check('field-type-picker-has-all-sections', async () => {
  await page.locator('button').filter({ hasText: 'Дата начала работ' }).first().click();
  // Ждём РАСКРЫТИЕ карточки поля: схема типа уже в странице, запроса за раскрытием нет.
  await settled(page);
  await page.locator('button').filter({ hasText: /^Дата$/ }).first().click();
  // Ждём открытие диалога пикера. Разделы в нём собираются из тех же
  // реестров, что уже загружены переходом на страницу, — ждать сервер здесь нечего.
  await settled(page);
  const t = await page.locator('[role=dialog]').last().innerText();
  // innerText отдаёт регистр, каким текст НАРИСОВАН: пока заголовки групп были капсом, ждали капс.
  for (const section of ['Базовые', 'Типы полей (реестр)', 'Перечисления', 'Составные типы']) {
    if (!t.includes(section)) throw new Error(`в пикере нет раздела «${section}»`);
  }
});

/**
 * Выбор пишет обратно пару {type, typeId} — это `decodeFieldType`, разбор строки «вид::цель».
 * Ошибись он видом, поле молча стало бы другим типом, а сводка показала бы что-то третье.
 */
await check('field-type-pick-updates-summary', async () => {
  const picker = page.locator('[role=dialog]').last();
  await picker.getByRole('option').filter({ hasText: /^Флаг/ }).first().click();
  // Ждём перерисовку карточки после ЛОКАЛЬНОЙ правки: выбор типа поля пишется в состояние
  // редактора, на сервер он уходит только кнопкой «Сохранить», которую эта проверка не нажимает.
  await settled(page);
  const card = page.locator('button').filter({ hasText: 'ДатаНачалаРабот' }).first();
  const t = await card.innerText();
  if (!/Флаг/.test(t)) throw new Error(`сводка поля не стала «Флаг»: ${t.replace(/\s+/g, ' ').slice(0, 120)}`);
});

// ── Реестр редакторов: правка формы поднимается в шапку страницы ──────────────
await check('dirty-badge-reaches-page-header', async () => {
  const t = await page.locator('body').innerText();
  if (!t.includes('есть изменения'))
    throw new Error('шапка не узнала о правке — реестр редакторов до неё не донёс');
});

/**
 * Уход с несохранённым обязан спросить. Это связка реестра (`anyDirty`) и `useDirtyGuard`, которые
 * теперь живут в разных модулях: не сойдись они, переход прошёл бы молча и правка исчезла бы.
 */
await check('leave-guard-asks-before-switching-type', async () => {
  await page.locator('button').filter({ hasText: /^Приложение АОСР/ }).first().click();
  // Ждём появление диалога-гарда: перехват ухода целиком в браузере, запроса нет.
  await settled(page);
  const t = await page.locator('body').innerText();
  if (!/Несохранённые изменения/.test(t)) throw new Error('переход прошёл без вопроса о несохранённом');
  await page.locator('button').filter({ hasText: /^Не сохранять$/ }).first().click();
  // Ждём закрытие диалога и отрисовку выбранного типа. «Не сохранять» правку именно
  // БРОСАЕТ: запроса, ответ которого стоило бы дождаться, здесь нет по смыслу.
  await settled(page);
});

// ── Проверка сборки Typst-блоков ──────────────────────────────────────────────
await check('typst-blocks-check-reports-result', async () => {
  await page.locator('button').filter({ hasText: 'Typst-блоки' }).first().click();
  // Ждём раскрытие панели. Ответ самой проверки блоков ждётся состоянием ниже.
  await settled(page);
  await page.locator('button').filter({ hasText: 'Проверить блоки' }).first().click();
  // Ждём состояние, а не время: на холодном API первый ответ приходит позже фиксированных
  // четырёх секунд, и проверка краснела БЕЗ поломки — ровно тот же промах, что уже описан у
  // первой проверки этого файла — поэтому срок здесь щедрый, а не подогнанный.
  await page.waitForFunction(
    () => /Все Typst-блоки собираются|Проблемы сборки блоков/.test(document.body.innerText),
    null, { timeout: 25000 },
  ).catch(e => {
    // Своё сообщение — ТОЛЬКО на истечение срока. «Target closed», уход страницы или исключение
    // внутри функции — другие причины, и подмена их на «не вернула результата» увела бы разбор
    // отказа CI по ложному следу: сообщение называло бы не то, что случилось.
    if (e?.name === 'TimeoutError') throw new Error('проверка блоков не вернула результата');
    throw e;
  });
});

// ── Типы полей: превью вариантов перечисления в строке списка ─────────────────
await check('enum-preview-in-list', async () => {
  await page.goto(`${BASE}/field-types`, { waitUntil: 'networkidle' });
  await page.locator('button').filter({ hasText: /^Перечисления$/ }).first().click();
  // Ждём появления строки со счётчиком вариантов, а не времени: вкладка переключается по уже
  // загруженным данным, но `allInnerTexts()` ниже сам ничего не дожидается — он отдаёт то, что
  // есть В ЭТОТ МОМЕНТ, и на ещё пустом списке проверка сказала бы «перечислений длиннее трёх
  // вариантов нет», то есть объявила бы отсутствие материала вместо ожидания.
  await page.getByText(/\d+ вар\./).first().waitFor({ timeout: 15_000 });
  // Утверждение считает: у перечисления с N > 3 вариантами превью показывает три подписи и хвост
  // «(+N−3)». Слабое «где-то на странице есть запятая» тут не годится — оно оставалось бы зелёным
  // и при пустом превью (проверено: запятых на странице хватает и без него).
  const rows = (await page.locator('button').allInnerTexts()).map(s => s.replace(/\s+/g, ' ').trim());
  const long = rows.map(s => [s, /(\d+) вар\./.exec(s)])
                   .filter(([, m]) => m && Number(m[1]) > 3);
  if (!long.length) throw new Error('в реестре нет перечисления длиннее трёх вариантов — проверять нечего');
  for (const [row, m] of long) {
    const tail = `(+${Number(m[1]) - 3})`;
    if (!row.includes(tail)) throw new Error(`у строки «${row.slice(0, 60)}» нет хвоста превью ${tail}`);
  }
});

await check('narrow-type-links-open-only-the-requested-definition', async () => {
  const narrow = await browser.newPage({ viewport: { width: 420, height: 900 } });
  try {
    await login(narrow);
    const treeId = '86e53bd7-d606-41f0-bf95-c7cd41d80b0e';
    const groupId = 'ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9';
    const missingId = '00000000-0000-0000-0000-000000000001';
    const list = narrow.getByTestId('ld-nav');
    const detail = narrow.getByTestId('ld-detail');
    for (const [path, title] of [
      ['/composite-types?type=' + groupId, 'Группа'],
      ['/field-types?mode=enum&type=' + treeId, 'Дерево групп'],
    ]) {
      await narrow.goto(BASE + path);
      await detail.getByText(title, { exact: true }).first().waitFor({ state: 'visible' });
      if (await list.isVisible()) throw new Error('Ссылка на «' + title + '» оставила открытым список');
    }

    for (const [path, registry] of [
      ['/composite-types?type=' + missingId, 'document-types'],
      ['/document-types?type=' + groupId, 'document-types'],
      ['/field-types?mode=primitive&type=' + treeId, 'primitive-types'],
    ]) {
      const loaded = narrow.waitForResponse(r => new URL(r.url()).pathname === '/api/' + registry);
      await narrow.goto(BASE + path);
      if (!(await loaded).ok()) throw new Error('Не загружен реестр ' + registry);
      // Сообщение внутри скрытой правой области появляется только после разрешения адреса.
      await detail.getByText('Тип по этой ссылке недоступен. Выберите тип из списка.').waitFor({ state: 'attached' });
      if (!await list.isVisible() || await detail.isVisible()) throw new Error('Открылась чужая карточка по адресу ' + path);
    }
  } finally {
    await narrow.close();
  }
});

await check('protected-descendant-conflict-keeps-schema-rename-as-draft', async () => {
  const editor = await browser.newPage({ viewport: { width: 1500, height: 1100 } });
  try {
    const token = await page.evaluate(() => localStorage.getItem('access_token') ?? sessionStorage.getItem('access_token'));
    await editor.addInitScript(value => localStorage.setItem('access_token', value), token);
    const id = '1c2a0000-76a2-42d2-8d38-033fc768f880';
    const reason = 'Ключ «КлючНаследника» занят защищённым полем наследника.';
    const type = {
      id, name: 'Тип для проверки переноса', code: 'ПроверкаПереноса', kind: 'Composite', module: 'core',
      isAbstract: false, allowsProxy: false, parentId: null, editLevel: 'Open', storage: 'SharedObject',
      schema: { fields: [{ key: 'СтарыйКлюч', title: 'Проверяемое поле', type: 'string' }] },
      definitionActions: { editMetadata: true, editSchema: true, editFieldTitles: true, editPrint: true },
    };
    let update;
    let migrationCalls = 0;
    await editor.route(/\/api\/document-types(?:\/|\?|$)/, async route => {
      const { pathname } = new URL(route.request().url());
      if (pathname === '/api/document-types') return route.fulfill({ json: [type] });
      if (pathname === '/api/document-types/' + id + '/identity-impact') return route.fulfill({ json: { changed: false } });
      if (pathname === '/api/document-types/' + id + '/schema') {
        update = route.request().postDataJSON();
        return route.fulfill({ status: 409, json: { error: reason } });
      }
      if (pathname === '/api/document-types/' + id + '/migrate-field-key') {
        migrationCalls++;
        return route.fulfill({ status: 409, json: { error: reason } });
      }
      return route.continue();
    });

    await editor.goto(`${BASE}/composite-types?type=${id}`);
    const detail = editor.getByTestId('ld-detail');
    await detail.getByRole('button', { name: /Проверяемое поле/ }).click();
    await detail.getByRole('button', { name: /Изменить ключ.*осиротит/ }).click();
    await editor.getByRole('dialog', { name: 'Изменить ключ поля?' }).getByRole('button', { name: 'Изменить ключ' }).click();
    const key = detail.getByRole('textbox', { name: 'Ключ поля' });
    await key.fill('КлючНаследника');
    const save = detail.getByRole('button', { name: 'Сохранить', exact: true });
    await save.click();
    await detail.getByText(reason, { exact: true }).waitFor();
    const rename = update?.fieldKeyRenames?.[0];
    if (update?.fieldKeyRenames?.length !== 1 || rename.oldKey !== 'СтарыйКлюч' || rename.newKey !== 'КлючНаследника')
      throw new Error('В запросе сохранения отсутствует пара ключей для проверки наследников');
    await save.and(detail.locator('button:enabled')).waitFor();
    if (await key.inputValue() !== 'КлючНаследника')
      throw new Error('После отказа потерян черновик переименования');
    if (migrationCalls !== 0 || await editor.getByRole('dialog', { name: 'Перенести данные документов на новый ключ?' }).isVisible())
      throw new Error('Перенос предложен после отказа в сохранении схемы');
  } finally {
    await editor.close();
  }
});

// ── Шаблоны: версии собраны в группы по имени ─────────────────────────────────
await check('template-versions-grouped-by-name', async () => {
  await page.goto(`${BASE}/templates`, { waitUntil: 'networkidle' });
  await page.locator('button').filter({ hasText: /Тип документа|Выберите тип/ }).first().click();
  // Ждём открытие диалога выбора типа; типы в нём уже загружены переходом.
  await settled(page);
  const picker = page.locator('[role=dialog]').last();
  // Выбор типа ТЯНЕТ ДАННЫЕ: версии шаблона приходят запросом `GET /api/templates?documentTypeId=…`.
  // Ждём его ответ, а не 3 секунды: на холодном API ответ приходит позже, и группировка версий
  // проверялась бы на пустом списке — «нет группы с несколькими версиями», то есть проверка
  // объявляла бы, что проверять нечего, вместо того чтобы дождаться данных.
  const templates = answerTo('GET', /\/api\/templates\?/);
  await picker.getByRole('option').filter({ hasText: /АОСР/ }).first().click();
  await expectOk(templates, 'загрузка версий шаблона');
  // Ответ получен — осталась отрисовка. Сказать о её отсутствии словами — дело утверждения ниже,
  // поэтому истечение срока здесь глотаем: у утверждения есть имя типа и понятное сообщение.
  await page.waitForFunction(
    () => !document.body.innerText.includes('Выберите тип документа'),
    null, { timeout: 10_000 }).catch(() => {});
  if (/Выберите тип документа/.test(await page.locator('body').innerText()))
    throw new Error('тип не выбрался');
  // Ищем по кнопкам списка: текст страницы целиком включает и редактор, где «v1» встречается в Typst.
  const labels = (await page.locator('button').allInnerTexts()).map(s => s.replace(/\s+/g, ' ').trim());
  const groups = labels.map(s => /^(.+?) v(\d+)$/.exec(s)).filter(Boolean);
  const versions = labels.map(s => /^v(\d+)\b/.exec(s)).filter(Boolean).map(m => Number(m[1]));
  if (!groups.length || versions.length < 2)
    throw new Error(`нет группы с несколькими версиями — проверять нечего: ${labels.slice(-8).join(' | ')}`);
  // 1. Группировка складывает версии под ОДНО имя: сломайся она — имя стало бы двумя строками.
  const names = groups.map(m => m[1]);
  const dup = names.find((n, i) => names.indexOf(n) !== i);
  if (dup) throw new Error(`имя «${dup}» в списке дважды — версии не сложились в группу`);
  // 2. Внутри группы версии отсортированы по убыванию, поэтому на строке стоит САМАЯ СВЕЖАЯ.
  const shown = Number(groups[0][2]);
  const newest = Math.max(...versions);
  if (shown !== newest)
    throw new Error(`на строке группы v${shown}, а самая свежая версия v${newest} — порядок внутри группы потерян`);
});

/**
 * Счётчик у «Параметров шаблона» — это длина разобранного JSON-объявления (`parseTemplateParams`).
 * Разбор защищён try/catch и на любой беде отдаёт пустой список: сломайся он — панель просто
 * называлась бы «Параметры шаблона» без числа, и объявленные параметры пропали бы молча.
 */
await check('template-params-parsed-from-declaration', async () => {
  const labels = (await page.locator('button').allInnerTexts()).map(s => s.replace(/\s+/g, ' ').trim());
  const panel = labels.find(s => s.startsWith('Параметры шаблона'));
  if (!panel) throw new Error('панели параметров шаблона на странице нет');
  if (!/\(\d+\)$/.test(panel))
    throw new Error(`у панели нет числа параметров — объявление не разобралось: «${panel}»`);
});

// ── Владелец типа (issue #955) ────────────────────────────────────────────────
//
// Проверяется не «поле есть на странице», а то, ради чего признак заведён: владелец виден, его
// можно сменить, и правило «опора ядра — ядро» доезжает до экрана ОТКАЗОМ, называющим тип.
//
// ⚠️ Чего здесь нет и быть не может: «типы выключенного модуля не предлагаются». Модуль в сборке
// один, а единственный модуль не выключить — пустая настройка означает умолчание, а не «ничего».
// Эта ветка проверена чистым тестом (typeOwners.test.ts) и станет проверяемой живьём со вторым
// модулем.
/**
 * Запрос к API ИЗ СТРАНИЦЫ, её же токеном. Из Node это делать нельзя: адрес API у дев-сервера и у
 * собранного клиента в CI разный, а страница в обоих случаях ходит по одному и тому же `/api`.
 */
// ── «+ Вставить поле» в окне нового типа — слой над окном (#1537, [UI-49]) ─────
/**
 * Список полей у формулы был `absolute` внутри окна: прокручиваемое тело и `overflow-hidden` окна его
 * срезали, а Esc закрывал не список, а всё окно. Проверяем точкой, как календарь в окне оплаты:
 * `elementFromPoint` в центре последнего пункта обязан попасть в сам список. Полей больше, чем
 * помещается в окне, — расчётное последнее, и список открывается у нижнего края тела окна.
 * Ничего не сохраняет: окно закрывается «Отменой».
 */
await check('insert-field-list-is-a-layer-over-the-window', async () => {
  await page.goto(`${BASE}/document-types`, { waitUntil: 'networkidle' });
  await page.getByRole('button', { name: 'Добавить тип документа' }).click();
  const dialog = page.getByRole('dialog', { name: 'Новый тип документа' });
  await dialog.waitFor({ timeout: 10_000 });
  // Фокус после «Добавить поле» — в «Название» новой карточки (#526): ключ выводится из него. Печатаем,
  // только когда фокус туда встал: до этого он на кнопке, знаки пропали бы, поле осталось без ключа и
  // выпало бы из списка — и отказ ниже винил бы слой, а не набор.
  for (const title of ['Количество', 'Цена', 'Масса', 'Длина', 'Ширина', 'Сумма']) {
    await dialog.getByRole('button', { name: 'Добавить поле' }).click();
    await page.waitForFunction(() => document.activeElement?.tagName === 'INPUT', null, { timeout: 5_000 });
    await page.keyboard.type(title);
    const typed = await page.evaluate(() => document.activeElement?.value);
    if (typed !== title) throw new Error(`название поля не набралось: «${typed}» вместо «${title}»`);
  }
  await dialog.getByText('Вычисляемое (формула)').last().click();
  const trigger = dialog.getByRole('button', { name: '+ Вставить поле' });
  // Кнопка — у нижнего края видимой части тела окна: список под ней обязан свисать за край. Без этого
  // он мог поместиться и в прокручиваемом теле — и проверка не отличила бы слой от `absolute`.
  await trigger.evaluate(el => el.scrollIntoView({ block: 'end' }));
  await trigger.click();
  const list = page.getByRole('dialog', { name: 'Вставить поле' });
  await list.waitFor({ timeout: 5_000 });
  const last = list.getByRole('button').last();
  const box = await placedBox(last, 'список «Вставить поле»');
  // Точка — в самом списке, а не «в каком-нибудь слое Radix»: так проверка ловит обрезку, а не способ.
  const covered = await list.evaluate((el, [x, y]) => {
    const hit = document.elementFromPoint(x, y);
    return hit && el.contains(hit) ? null : (hit?.outerHTML.slice(0, 160) ?? 'за экраном');
  }, [box.x + box.width / 2, box.y + box.height / 2]);
  if (covered) throw new Error(`последний пункт списка не виден — в его точке: ${covered}`);

  await page.keyboard.press('Escape');
  await list.waitFor({ state: 'hidden', timeout: 5_000 });
  if (!(await dialog.isVisible())) throw new Error('Esc в списке закрыл окно нового типа');
  await focusLandsOn(trigger, 'после Esc фокус не вернулся на «+ Вставить поле»');
  // Tab с последнего пункта — дальше по форме, в формулу: слой в конце body, вне порядка Tab окна.
  await trigger.click();
  await list.waitFor({ timeout: 5_000 });
  await last.focus();
  await page.keyboard.press('Tab');
  await list.waitFor({ state: 'hidden', timeout: 5_000 });
  if (!(await page.evaluate(() => document.activeElement?.tagName === 'TEXTAREA')))
    throw new Error('Tab с последнего пункта не увёл фокус в формулу');
  // Кнопку прокрутили из видимой части тела окна — список закрывается, а не прячется с фокусом в
  // невидимом фильтре; фокус — на кнопке. Окно браузера ниже: при высоте 1100 тело окна прокручивается
  // всего на треть экрана, и кнопку из вида не унести ни в одну сторону.
  const viewport = page.viewportSize();
  await page.setViewportSize({ width: viewport.width, height: 700 });
  try {
    await trigger.evaluate(el => el.scrollIntoView({ block: 'end' }));
    await trigger.click();
    await list.waitFor({ timeout: 5_000 });
    const frame = await dialog.boundingBox();
    await page.mouse.move(frame.x + 40, frame.y + frame.height / 2);
    await page.mouse.wheel(0, -3000);
    // Ждём закрытия, а не невидимости: спрятанный `hideWhenDetached` слой Playwright тоже считает hidden.
    await list.waitFor({ state: 'detached', timeout: 5_000 }).catch(() => {
      throw new Error('кнопку прокрутили из вида, а список только спрятан: фокус и набор — в невидимом фильтре');
    });
    await focusLandsOn(trigger, 'список закрылся прокруткой, но фокус не на «+ Вставить поле»');
  } finally {
    await page.setViewportSize(viewport);
  }
  await dialog.getByRole('button', { name: 'Отмена', exact: true }).click();
  await dialog.waitFor({ state: 'hidden', timeout: 5_000 });
});

async function api(method, path, body) {
  return page.evaluate(async ([m, p, b]) => {
    const token = localStorage.getItem('access_token') || sessionStorage.getItem('access_token');
    const res = await fetch(`/api${p}`, {
      method: m,
      headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` },
      body: b === null ? undefined : JSON.stringify(b),
    });
    const text = await res.text();
    if (!res.ok) throw new Error(`${m} ${p} → ${res.status} ${text.slice(0, 200)}`);
    return text ? JSON.parse(text) : null;
  }, [method, path, body ?? null]);
}

// Два своих типа вместо чужих: типы заказчика связаны между собой, и «первый попавшийся
// составной» тянет за собой чужие опоры — проверка проверяла бы их, а не правило.
const stamp = Date.now().toString(36).slice(-6);
const OWNED = `Владелец ${stamp}`;
const LEANING = `Опора ${stamp}`;
let ownedId = null;
let leaningId = null;

await page.goto(`${BASE}/composite-types`, { waitUntil: 'networkidle' });

/**
 * Открыть составной тип по имени.
 *
 * ⚠️ Через ПОИСК, а не прямым щелчком по списку: список сгруппирован в аккордеоны, и группа «без
 * группы» по умолчанию свёрнута — её содержимого в DOM нет вовсе. Первая редакция проверки
 * щёлкала по имени напрямую и падала по таймауту, хотя тип был на месте.
 */
async function openComposite(name) {
  const search = page.getByPlaceholder('Поиск типа…');
  await search.fill(name);
  // Ждём перефильтровку рейла: поиск отбирает УЖЕ загруженный список в браузере, запроса за
  // ним нет. Щелчок ниже и сам дожидается появления кнопки.
  await settled(page);
  await page.locator('button').filter({ hasText: name }).first().click();
  // Ждём не время, а заголовок ОТКРЫТОГО типа. Имя штампованное и уникальное, поэтому такое
  // ожидание отличает «деталь показывает нужный тип» от «на экране всё ещё предыдущий» — а пауза
  // не отличала: полторы секунды молчали и о том, и о другом.
  await page.getByRole('heading', { name, level: 2 }).waitFor({ timeout: 15_000 });
}

await check('type-owner-is-visible-and-changeable', async () => {
  ownedId = (await api('POST', '/document-types', {
    name: OWNED, code: `OWN${stamp}`, kind: 'Composite',
    schema: '{"fields":[]}', module: 'core',
  })).id;
  leaningId = (await api('POST', '/document-types', {
    name: LEANING, code: `LEAN${stamp}`, kind: 'Composite',
    schema: '{"fields":[]}', module: 'core',
  })).id;
  await page.reload({ waitUntil: 'networkidle' });

  await openComposite(OWNED);
  // Утверждение о ЧАСТИ экрана ищется в этой части: селектор владельца адресуется своей ролью и
  // именем, а не текстом всей страницы, где слово «Ядро» могло бы встретиться где угодно.
  const owner = page.getByRole('combobox', { name: 'Владелец' }).first();
  if (!(await owner.count())) throw new Error('в параметрах типа нет выбора владельца');
  const before = (await owner.innerText()).trim();
  if (!['Ядро', 'Исполнительная документация'].includes(before))
    throw new Error(`владелец показан не словами: «${before}»`);

  await owner.click();
  // Ждём раскрытие списка Radix Select; варианты уже в странице.
  await settled(page);
  // Щелчок по варианту И ЕСТЬ сохранение: владельца пишет мгновенная мутация
  // `PUT /api/document-types/{id}/module` — отдельной кнопки «Сохранить» у этого поля нет. Поэтому
  // ждём ОТВЕТ, а не 1,5 секунды: `reload()` ниже обрывал недошедший запрос, владелец оставался
  // прежним, и проверка падала словами «смена владельца не пережила перезагрузку» — то есть винила
  // продукт в том, что сделал сам прогон.
  const owned = answerTo('PUT', /\/api\/document-types\/[0-9a-f-]+\/module$/);
  await page.getByRole('option', { name: 'Исполнительная документация' }).first().click();
  await expectOk(owned, 'смена владельца');

  await page.reload({ waitUntil: 'networkidle' });
  await openComposite(OWNED);
  const after = (await page.getByRole('combobox', { name: 'Владелец' }).first().innerText()).trim();
  if (after !== 'Исполнительная документация')
    throw new Error(`смена владельца не пережила перезагрузку: «${after}»`);
});

await check('core-type-refuses-to-lean-on-a-module-type', async () => {
  // Тип ядра; ставим ему родителем тип, только что отданный модулю.
  await openComposite(LEANING);
  // Пикер адресуется ИМЕНЕМ (подпись связана через aria-labelledby), а не текстом кнопки: текст
  // у неё — выбранное значение, «— без родителя —», и совпал бы с любым другим пустым пикером.
  await page.getByRole('button', { name: /Родительский тип/ }).first().click();
  // Ждём открытие диалога пикера; типы в нём уже загружены.
  await settled(page);
  await page.locator('[role=dialog]').last().getByRole('option')
    .filter({ hasText: OWNED }).first().click();
  // Ждём закрытие диалога и перерисовку пикера: выбор родителя пишется в состояние формы, на
  // сервер он уходит только кнопкой «Сохранить» ниже.
  await settled(page);
  // Ждём ОТВЕТ на запись параметров (`PUT /api/document-types/{id}`), а не 2,5 секунды: пауза
  // короче ответа дала бы «отказ не доехал до экрана» — назвала бы поломкой правила то, что прогон
  // просто не дождался.
  const answered = answerTo('PUT', /\/api\/document-types\/[0-9a-f-]+$/);
  await page.locator('button').filter({ hasText: /^Сохранить/ }).first().click();
  const answer = await answered;
  // Здесь ОТКАЗ и есть ожидаемый исход, поэтому проверяем обратное: код 2xx означал бы, что
  // правило не сработало вовсе — и разбирать текст отказа было бы уже незачем.
  if (answer.ok()) throw new Error(`сервер принял опору ядра на тип модуля: ${answer.status()}`);
  // Отказ получен — осталась его отрисовка: ответ приходит РАНЬШЕ, чем форма покажет сообщение.
  // Истечение срока глотаем: об отсутствии сообщения скажут словами утверждения ниже.
  await page.waitForFunction(
    () => /Опора типа ядра обязана принадлежать ядру/.test(document.body.innerText),
    null, { timeout: 10_000 }).catch(() => {});

  const t = await page.locator('body').innerText();
  if (!/Опора типа ядра обязана принадлежать ядру/.test(t))
    throw new Error('отказ не доехал до экрана');
  // Отказ обязан НАЗВАТЬ тип: без имени чинить нечего, и такой отказ ничем не лучше кода 409.
  if (!t.includes(OWNED))
    throw new Error('в отказе не назван тип, из-за которого он случился');
  // И правка не сохранилась: «почти сохранил» было бы хуже отказа.
  const saved = await api('GET', `/document-types/${leaningId}`);
  if (saved.parentId) throw new Error('родитель всё-таки записался — отказ был только на экране');
});

// Свои типы за собой убираем: следом идут другие прогоны, и база должна остаться той же, какой была.
await check('temporary-types-are-cleaned-up', async () => {
  await api('DELETE', `/document-types/${leaningId}`);
  await api('DELETE', `/document-types/${ownedId}`);
  const left = (await api('GET', '/document-types')).filter(t => t.code.endsWith(stamp));
  if (left.length) throw new Error(`после уборки остались типы: ${left.map(t => t.code).join(', ')}`);
});

} finally {
  await browser.close();
}

// Код возврата, а не process.exit(): тот обрывает недописанный stdout. Остальные семь прогонов
// так и делают, этот отставал — и отставание стало заметно, когда набор поехал в CI, где итог
// уходит в лог, а не на терминал: терялись бы ровно те строки, ради которых лог и читают.
process.exitCode = summarize('Smoke редакторов типов и шаблонов');
