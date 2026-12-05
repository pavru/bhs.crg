// Клавиатурный smoke-тест (issue #107, раздел C).
// Прогоняет ключевые клавиатурные контракты по живому фронту без мыши:
//   • видимый фокус после Tab (:focus-visible) на ключевых экранах;
//   • командная палитра Ctrl/⌘+K открывается и закрывается по Esc;
//   • шпаргалка «?» открывается на неполевом фокусе и закрывается по Esc;
//   • шапка: поиск и «?» открывают палитру и справку, меню профиля проходится клавиатурой (#1430);
//   • Radix-диалоги возвращают фокус и ловятся Esc;
//   • чем закрывается модальный диалог — по его состоянию (issue #1235).
//
// Требует поднятых фронта (:5173) и бэка (:5000) — см. e2e/README.md.
//
// Запуск (Git Bash):  MSYS_NO_PATHCONV=1 node e2e/keyboard-smoke.mjs
// Код возврата: 0 — все проверки прошли, 1 — есть провал.

import { BASE, launchBrowser, login, createChecks, settled, until, accountAction } from './harness.mjs';

const PALETTE_INPUT = 'input[aria-label="Поиск и действия"]';
const { check, summarize } = createChecks();

const browser = await launchBrowser();
const page = await browser.newPage();
page.on('dialog', d => d.accept());

try {
  // ── Логин ──────────────────────────────────────────────────────────────────
  await check('login-token', () => login(page));

  // ── Видимый фокус после Tab на ключевых экранах ──────────────────────────────
  for (const route of ['/', '/document-sets', '/common-data', '/quality-docs', '/settings']) {
    await page.goto(`${BASE}${route}`);
    await page.waitForLoadState('networkidle');
    await check(`tab-focus-visible ${route}`, async () => {
      await page.evaluate(() => document.activeElement instanceof HTMLElement && document.activeElement.blur());
      await page.keyboard.press('Tab');
      const ok = await page.evaluate(() => {
        const el = document.activeElement;
        return !!el && el !== document.body && el.matches(':focus-visible');
      });
      if (!ok) throw new Error('после Tab активный элемент не :focus-visible');
    });
  }

  // ── Командная палитра Ctrl+K ────────────────────────────────────────────────
  await page.goto(`${BASE}/`);
  await page.waitForLoadState('networkidle');
  await check('ctrl-k-opens-palette', async () => {
    await page.keyboard.press('Control+k');
    await page.waitForSelector(PALETTE_INPUT, { state: 'visible', timeout: 3000 });
  });
  await check('palette-input-focused', async () => {
    const focused = await page.evaluate(sel => document.activeElement === document.querySelector(sel), PALETTE_INPUT);
    if (!focused) throw new Error('поле палитры не получило фокус при открытии');
  });
  await check('esc-closes-palette', async () => {
    await page.keyboard.press('Escape');
    await page.waitForSelector(PALETTE_INPUT, { state: 'hidden', timeout: 3000 });
  });
  // Действие палитры исполняет экран своей кнопкой (issue #1433): окно новой стройки, без черновика
  // до сохранения, — и параметр действия уходит из адреса, чтобы обновление не открыло его снова.
  await check('palette-runs-action', async () => {
    await page.keyboard.press('Control+k');
    await page.fill(PALETTE_INPUT, 'новая стройка');
    await page.keyboard.press('Enter');
    await page.getByRole('dialog', { name: 'Новая стройка' }).waitFor({ state: 'visible', timeout: 5000 });
    const url = new URL(page.url());
    if (url.pathname !== '/document-sets' || url.searchParams.has('do'))
      throw new Error(`адрес после действия: ${url.pathname}${url.search}`);
    await page.keyboard.press('Escape');
    await page.getByRole('dialog', { name: 'Новая стройка' }).waitFor({ state: 'hidden', timeout: 3000 });
  });

  // ── Шпаргалка «?» ───────────────────────────────────────────────────────────
  await check('question-opens-help', async () => {
    await page.evaluate(() => document.activeElement instanceof HTMLElement && document.activeElement.blur());
    await page.keyboard.press('?');
    await page.getByText('Горячие клавиши').first().waitFor({ state: 'visible', timeout: 3000 });
  });
  await check('esc-closes-help', async () => {
    await page.keyboard.press('Escape');
    await page.getByText('Горячие клавиши').first().waitFor({ state: 'hidden', timeout: 3000 });
  });

  // ── Шапка: видимые входы в палитру и справку, меню профиля (issue #1430) ─────
  await check('header-search-opens-palette', async () => {
    await page.getByRole('button', { name: /Найти счёт, стройку или действие/ }).click();
    await page.waitForSelector(PALETTE_INPUT, { state: 'visible', timeout: 3000 });
    await page.keyboard.press('Escape');
    await page.waitForSelector(PALETTE_INPUT, { state: 'hidden', timeout: 3000 });
  });
  await check('header-help-button-opens-help', async () => {
    await page.getByRole('button', { name: 'Справка и горячие клавиши' }).click();
    await page.getByText('Горячие клавиши').first().waitFor({ state: 'visible', timeout: 3000 });
    await page.keyboard.press('Escape');
    await page.getByText('Горячие клавиши').first().waitFor({ state: 'hidden', timeout: 3000 });
  });
  // Без мыши: фокус на аватар, Enter открывает, стрелки ходят по пунктам, Esc закрывает и
  // возвращает фокус на аватар.
  await check('account-menu-by-keyboard', async () => {
    const avatar = page.getByTestId('account-menu');
    if ((await avatar.getAttribute('aria-haspopup')) !== 'menu') throw new Error('у аватара нет aria-haspopup="menu"');
    if (!/профиль и оформление/.test((await avatar.getAttribute('aria-label')) ?? ''))
      throw new Error('у аватара нет имени с подписью меню');
    await avatar.focus();
    await page.keyboard.press('Enter');
    const menu = page.getByRole('menu');
    await menu.waitFor({ timeout: 3000 });
    const focusedItem = () => page.evaluate(() => (document.activeElement?.textContent ?? '').trim());
    await until(async () => { if ((await focusedItem()) !== 'Профиль и пароль') throw new Error(`фокус на «${await focusedItem()}»`); });
    await page.keyboard.press('ArrowDown');
    await until(async () => { if ((await focusedItem()) !== 'Светлая') throw new Error(`после ↓ фокус на «${await focusedItem()}»`); });
    await page.keyboard.press('Escape');
    await menu.waitFor({ state: 'hidden', timeout: 3000 });
    await until(async () => {
      const { focused, visible, outline } = await avatar.evaluate(button => {
        const { outlineStyle, outlineWidth } = getComputedStyle(button);
        return {
          focused: document.activeElement === button,
          visible: button.matches(':focus-visible'),
          outline: outlineStyle === 'solid' && outlineWidth === '3px',
        };
      });
      if (!focused)
        throw new Error('после Esc фокус не вернулся на аватар');
      if (!visible || !outline)
        throw new Error('после Esc на кнопке аккаунта нет видимого кольца фокуса');
    });
  });
  // Кнопка активности (issue #1431): одна вместо пилюли задач и колокольчика. Enter открывает
  // поповер, первый же Esc закрывает его — подсказка первой кнопки фокус больше не забирает.
  await check('activity-button-by-keyboard', async () => {
    const button = page.getByTestId('activity');
    if (!/уведомлени/i.test((await button.getAttribute('aria-label')) ?? ''))
      throw new Error('имя кнопки активности не называет уведомления');
    await button.focus();
    await page.keyboard.press('Enter');
    const popover = page.getByRole('dialog', { name: 'Активность' });
    await popover.waitFor({ timeout: 3000 });
    await popover.getByRole('heading', { name: 'Уведомления' }).waitFor({ timeout: 3000 });
    await page.keyboard.press('Escape');
    await popover.waitFor({ state: 'hidden', timeout: 3000 });
    await until(async () => {
      if (!(await page.evaluate(() => document.activeElement?.getAttribute('data-testid') === 'activity')))
        throw new Error('после Esc фокус не вернулся на кнопку активности');
    });
  });

  // ── Чем закрывается диалог (issue #1235) ────────────────────────────────────
  // Правило — по состоянию окна. Сама таблица проверена тестом `Modal`; здесь то, чего тест не
  // видит: настоящий щелчок по затемнению, настоящий фокус и слой, вложенный в диалог.
  const dialogs = () => page.locator('[role=dialog]').count();
  // Щелчок — только по затихшей странице. Слой Radix начинает слушать нажатия не в момент
  // появления окна, а таймером после него: щелчок, пришедший в этот зазор, окно не видит вовсе.
  // На дев-стенде зазор не ловится, в CI поймался — «лёгкий диалог не закрылся» при исправном коде.
  const outside = async () => { await settled(page); await page.mouse.click(6, 400); };
  const focusedText = () => page.evaluate(() => (document.activeElement?.textContent ?? '').trim());
  const hinted = () => page.evaluate(() => (document.querySelector('[data-modal-hint]')?.textContent ?? '').trim());
  const closed = () => until(async () => { if (await dialogs()) throw new Error('диалог не закрылся'); });
  const openBugReport = async () => {
    await accountAction(page, 'Сообщить о проблеме');
    await page.locator('[role=dialog] textarea').first().waitFor({ state: 'visible', timeout: 5000 });
  };

  await check('light-dialog-closes-on-outside-click', async () => {
    await page.evaluate(() => document.activeElement instanceof HTMLElement && document.activeElement.blur());
    await page.keyboard.press('?');
    await page.getByText('Горячие клавиши').first().waitFor({ state: 'visible', timeout: 3000 });
    await outside();
    await closed();
  });

  await check('empty-form-survives-outside-click-and-shows-exit', async () => {
    await openBugReport();
    await outside();
    await until(async () => { if ((await hinted()) !== 'Отмена') throw new Error('кнопка выхода не обведена'); });
    if (!(await dialogs())) throw new Error('пустая форма закрылась щелчком мимо');
  });

  await check('empty-form-closes-on-escape', async () => {
    await page.keyboard.press('Escape');
    await closed();
  });

  await check('typed-form-survives-outside-click-and-escape', async () => {
    await openBugReport();
    const field = page.locator('[role=dialog] textarea').first();
    await field.fill('набранное, которое жалко');
    await outside();
    await settled(page);
    if (!(await dialogs())) throw new Error('форма с набранным закрылась щелчком мимо');
    // Щелчок мимо курсор из поля не выносит: следующий пробел не должен стать «Отменой».
    if (!(await field.evaluate(el => el === document.activeElement))) throw new Error('щелчок мимо увёл фокус из поля');
    await page.keyboard.press('Escape');
    await until(async () => { if ((await focusedText()) !== 'Отмена') throw new Error('Esc не перенёс фокус на «Отмену»'); });
    if (!(await dialogs())) throw new Error('форма с набранным закрылась по Esc');
  });

  await check('exit-of-typed-form-asks-and-escape-continues', async () => {
    // Весь путь — с клавиатуры, без мыши: вопрос обязан забрать фокус, иначе на него не ответить.
    const question = page.getByText('Закрыть без сохранения?');
    await page.keyboard.press('Enter');   // фокус на «Отмене» — выход идёт той же охраной, что Esc
    await question.waitFor({ state: 'visible', timeout: 3000 });
    await until(async () => {
      if ((await focusedText()) !== 'Продолжить редактирование') throw new Error('вопрос не забрал фокус на безопасный ответ');
    });
    await page.keyboard.press('Escape');  // в вопросе над окном Esc — «Продолжить редактирование»
    await question.waitFor({ state: 'hidden', timeout: 3000 });
    if ((await page.locator('[role=dialog] textarea').first().inputValue()) !== 'набранное, которое жалко')
      throw new Error('набранное не уцелело');
    await until(async () => { if ((await focusedText()) !== 'Отмена') throw new Error('фокус не вернулся на «Отмену»'); });
    await page.keyboard.press('Enter');
    await question.waitFor({ state: 'visible', timeout: 3000 });
    await page.keyboard.press('Tab');     // с «Продолжить» на «Закрыть»
    await page.keyboard.press('Enter');
    await closed();
  });

  // Слой внутри диалога. Календарь и диалог — разные пакеты Radix; пока у них были разные копии
  // общей стопки слоёв, оба считали себя верхними, и Esc закрывал сразу оба.
  await check('escape-in-nested-calendar-closes-only-it', async () => {
    await page.goto(`${BASE}/periods`);
    await page.waitForLoadState('networkidle');
    await page.getByRole('button', { name: 'Закрыть период' }).first().click();
    const dlg = page.locator('[role=dialog]').last();
    await dlg.getByRole('button', { name: /календар/i }).last().click();
    const calendar = page.locator('[data-radix-popper-content-wrapper]');
    await calendar.waitFor({ state: 'visible', timeout: 3000 });
    await page.keyboard.press('Escape');
    await calendar.waitFor({ state: 'hidden', timeout: 3000 });
    await settled(page);
    if (!(await dialogs())) throw new Error('Esc в календаре закрыл и диалог');
    await page.keyboard.press('Escape');   // в самом диалоге ничего не набрано — теперь закрывается он
    await closed();
  });

  // Палитра поверх окна с правками (issue #1238): её команда увела бы со страницы вместе с окном —
  // правило закрытия обходилось двумя нажатиями. Вместо палитры окно показывает свой выход.
  await check('palette-does-not-open-over-dirty-dialog', async () => {
    await page.goto(`${BASE}/users`);
    await page.waitForLoadState('networkidle');
    await page.getByRole('button', { name: /Добавить пользователя/ }).click();
    const dlg = page.locator('[role=dialog]').last();
    await dlg.getByLabel(/Email/i).first().fill('palette-probe@bhs.local');
    await page.keyboard.press('Control+k');
    await dlg.locator('[data-modal-hint]').waitFor({ state: 'attached', timeout: 2000 });
    if (await page.locator(PALETTE_INPUT).count()) throw new Error('палитра открылась поверх окна с правками');
    if (await dialogs() !== 1) throw new Error(`ожидалось одно окно, открыто ${await dialogs()}`);
  });
} finally {
  await browser.close();
}

// Код возврата, а не process.exit(): тот обрывает недописанный stdout, и при перенаправлении
// вывода в файл последние строки итога теряются.
process.exitCode = summarize('Клавиатурный smoke');
