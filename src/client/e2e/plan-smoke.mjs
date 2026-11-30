// Plan-29. Семь отдельных пользователей на синтетических данных выделенного стенда.
import assert from 'node:assert/strict';
import { BASE, callApi, createChecks, launchBrowser, login, railSection, settled } from './harness.mjs';
import { PLAN_ESTIMATE, PLAN_SCHEDULE, PLAN_SEATS, planSeatEmail } from './seed-plan.mjs';

const { SMOKE_PLAN29_CONSTRUCTION_ID: siteId, SMOKE_PLAN29_ESTIMATE_ID: estimateId,
  SMOKE_PLAN29_REVISION_ID: revisionId, SMOKE_PLAN29_OFFER_ID: offerId, SMOKE_PLAN29_SCHEDULE_ID: scheduleId } = process.env;
assert(siteId && estimateId && revisionId && offerId && scheduleId, 'Нужны переменные SMOKE_PLAN29_* из seed-plan.mjs.');

const password = process.env.SMOKE_USER_PASSWORD || 'Demo12345!';
const browser = await launchBrowser();
const { check, summarize } = createChecks();
const button = (page, name) => page.getByRole('button', { name, exact: true });

async function checkEstimate(page, seat) {
  await page.goto(`${BASE}/estimates/${estimateId}`);
  await page.getByRole('heading', { name: PLAN_ESTIMATE, exact: true }).waitFor();
  await page.getByRole('tab', { name: 'Ред. 2 · действующая', exact: true }).click();
  await page.getByRole('button', { name: /^Раздел / }).first().click();
  if (!seat.cost) await page.getByText('скрыто правами', { exact: true }).first().waitFor();
  await page.getByRole('radio', { name: 'Распределение', exact: true }).click();
  await page.getByText(/распределено \d+ из \d+/i).first().waitFor();
}

async function checkOffer(page) {
  await page.goto(`${BASE}/offers/${offerId}`);
  await page.getByRole('tab', { name: 'Версии', exact: true }).click();
  await page.getByRole('link', { name: 'Открыть версию 1', exact: true }).click();
  await page.getByRole('heading', { name: 'Версия 1 · только чтение', exact: true }).waitFor();
}

async function checkSchedule(page) {
  await page.goto(`${BASE}/document-sets/${siteId}/estimates`);
  await button(page, 'График').click();
  await page.getByRole('link', { name: PLAN_SCHEDULE, exact: true }).click();
  await page.getByRole('heading', { name: PLAN_SCHEDULE, exact: true }).waitFor();
  await page.getByText('Монтажная работа (Plan-29)', { exact: true }).first().waitFor();
}

async function verifyApi(page, seat) {
  for (const [allowed, path] of [
    [seat.estimates, `/plan/revisions/${revisionId}/rows`],
    [seat.offers, `/plan/offers/${offerId}`],
    [seat.schedule, `/plan/schedules/${scheduleId}`],
  ]) {
    const result = await callApi(page, 'GET', path);
    assert.equal(result.status, allowed ? 200 : 403, `${seat.title}, GET ${path}`);
  }
}

try {
  for (const seat of PLAN_SEATS) {
    await check(`plan29-${seat.key}`, async () => {
      const page = await browser.newPage({ viewport: { width: 1500, height: 1000 } });
      const refused = [];
      const errors = [];
      const watch = response => {
        const pathname = new URL(response.url()).pathname;
        if (pathname.startsWith('/api/') && response.status() === 403) refused.push(`${response.request().method()} ${pathname}`);
      };
      page.on('response', watch);
      page.on('pageerror', error => errors.push(error.message));
      try {
        await login(page, planSeatEmail(seat), password);
        await page.getByRole('navigation', { name: 'Разделы' }).waitFor();
        assert.equal(await railSection(page, 'Планы').count(), seat.estimates ? 1 : 0);
        if (seat.estimates) await checkEstimate(page, seat);
        if (seat.offers) await checkOffer(page);
        if (seat.schedule) await checkSchedule(page);
        await settled(page);
        assert.deepEqual(refused, [], `${seat.title}: интерфейс получил 403`);
        assert.deepEqual(errors, [], `${seat.title}: ошибки страницы`);
        page.off('response', watch);
        await verifyApi(page, seat);
      } finally {
        await page.close();
      }
    });
  }
} finally {
  await browser.close();
  process.exitCode = summarize('Роли Plan-29');
}
