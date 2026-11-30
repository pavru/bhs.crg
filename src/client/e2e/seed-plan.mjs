// Отдельная стройка для ролевого прогона Plan-29. Запуск после общего посева и перезапуска API.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { importFile } from './seed-estimates.mjs';

export const PLAN_SITE = 'Стройка для проверки ролей Plan-29';
export const PLAN_ESTIMATE = 'Смета для проверки ролей Plan-29';
export const PLAN_SCHEDULE = 'График для проверки ролей Plan-29';
const LIMITED = 'Сметчик без себестоимости (Plan-29)';
const DATE = '2026-11-29';

export const PLAN_SEATS = [
  { key: 'estimator', role: 'Estimator', title: 'Сметчик', estimates: true, cost: true },
  { key: 'limited', role: null, title: LIMITED, estimates: true },
  { key: 'manager', role: 'ProjectManager', title: 'Менеджер проекта', estimates: true, offers: true, schedule: true },
  { key: 'supplier', role: 'Supplier', title: 'Снабженец' },
  { key: 'installer', role: 'Installer', title: 'Монтажник' },
  { key: 'engineer', role: 'User', title: 'Инженер ИД' },
  { key: 'executive', role: 'Executive', title: 'Руководитель', estimates: true, cost: true, offers: true, schedule: true },
];

export const planSeatEmail = seat => `plan29-${seat.key}@bhs.local`;

async function seedSeats(api, password) {
  const roles = await api('GET', '/roles');
  const estimator = roles.find(role => role.name === 'Estimator');
  assert(estimator?.permissions.includes('plan.estimate.cost'), 'В системной роли Сметчик нет права на себестоимость.');
  const permissions = estimator.permissions.filter(code => code !== 'plan.estimate.cost').sort();
  const limited = roles.find(role => role.title === LIMITED) ?? await api('POST', '/roles', { title: LIMITED, permissions });
  assert.deepEqual([...limited.permissions].sort(), permissions, 'Права тестовой роли разошлись с правами сметчика.');

  const users = await api('GET', '/users');
  for (const seat of PLAN_SEATS) {
    const email = planSeatEmail(seat);
    const role = seat.role ?? limited.name;
    const user = users.find(item => item.email?.toLowerCase() === email);
    if (user) assert.deepEqual(user.roles.map(item => item.name), [role], `Роли ${email} изменились.`);
    else await api('POST', '/users', { email, displayName: `${seat.title} (посев)`, password, roles: [role] });
  }
}

async function seedEstimates({ api, apiBase, token, constructionId, sectionId }) {
  const existing = (await api('GET', `/plan/estimates?constructionId=${constructionId}`)).items;
  const findOrImport = async (name, kind) => existing.find(estimate => estimate.name === name)
    ?? (await importFile({ api, apiBase, token, form: { constructionId, 'newEstimate.name': name, 'newEstimate.kind': kind } })).estimate;

  const first = await findOrImport(PLAN_ESTIMATE, 'main');
  await findOrImport('Дополнительная смета (Plan-29)', 'additional');
  const estimateId = first.id;
  const path = `/plan/estimates/${estimateId}`;
  let estimate = await api('GET', path);
  if (!estimate.revisions.some(revision => revision.number === 2)) {
    await importFile({ api, apiBase, token, form: { constructionId, estimateId }, extra: true });
    estimate = await api('GET', path);
  }
  const revision = estimate.revisions.find(item => item.number === 2);
  if (estimate.currentRevisionId !== revision.id) {
    await api('POST', `${path}/current-revision`, { revisionId: revision.id }, { 'If-Match': estimate.version });
  }

  const distributionPath = `/plan/revisions/${revision.id}/distribution`;
  const distribution = await api('GET', distributionPath);
  const section = distribution.rules[0];
  assert(section, 'В редакции Plan-29 нет разделов ЛСР.');
  if (section.target?.sectionId !== sectionId) {
    await api('PUT', `${distributionPath}/rules`, { lsrSectionCode: section.lsrSectionCode, target: { kind: 'section', sectionId } },
      { 'If-Match': distribution.version });
  }
  return { estimateId, revisionId: revision.id };
}

async function seedOffer(api, constructionId, revisionId) {
  const root = '/plan/offers';
  const offers = await api('GET', `${root}?constructionId=${constructionId}`);
  const found = offers.items.find(item => item.revision?.id === revisionId && item.date === DATE);
  let offer = found ? await api('GET', `${root}/${found.id}`) : await api('POST', root, { revisionId, date: DATE, markup: 12 });
  const post = (action, body) => api('POST', `${root}/${offer.id}/${action}`, body, { 'If-Match': offer.version });
  if (offer.currentVersion === 1) {
    if (offer.status === 'draft') offer = await post('send', { sentOn: DATE });
    offer = await post('versions');
  }
  if (offer.status === 'draft') offer = await post('send', { sentOn: DATE });
  assert.deepEqual([offer.currentVersion, offer.status], [2, 'sent']);
  return offer.id;
}

async function seedSchedule(api, constructionId) {
  const scheduleRoot = '/plan/schedules';
  const schedules = await api('GET', `${scheduleRoot}?constructionId=${constructionId}`);
  const entry = schedules.find(item => item.name === PLAN_SCHEDULE) ?? await api('POST', scheduleRoot, {
    constructionId, revisionId: null, creationKey: randomUUID(), name: PLAN_SCHEDULE,
  });
  const path = `${scheduleRoot}/${entry.id}`;
  const graph = await api('GET', path);
  const unitType = (await api('GET', '/document-types')).find(item => item.code === 'ЕдиницаИзмерения');
  const unit = unitType && (await api('GET', `/common-data?purpose=choice&typeId=${unitType.id}`)).find(item => item.displayName === 'шт');
  assert(unit, 'Для графика нужна единица «шт» из общего посева.');

  const workIds = [];
  const names = ['Подготовительная работа (Plan-29)', 'Монтажная работа (Plan-29)'];
  for (const [index, name] of names.entries()) {
    const candidates = await api('GET', `/work-types?purpose=choice&q=${encodeURIComponent(name)}`);
    const workType = candidates.find(item => item.displayName === name) ?? await api('POST', '/work-types', {
      displayName: name,
      data: JSON.stringify({ Код: `E2E-P29-${index + 1}`, Наименование: name,
        ЕдиницаИзмерения: { $ref: 'catalog', entryId: unit.id, displayName: unit.displayName } }),
    });
    const work = graph.works.find(item => item.workTypeId === workType.id) ?? await api('POST', `${path}/works`, {
      workTypeId: workType.id,
      work: { volume: 1, start: `2026-12-0${2 + index * 2}`, end: `2026-12-0${3 + index * 2}` },
    });
    workIds.push(work.id);
  }
  const [predecessorId, successorId] = workIds;
  if (!graph.links.some(link => link.predecessorId === predecessorId && link.successorId === successorId)) {
    await api('POST', `${path}/links`, { predecessorId, successorId, kind: 'fs', lag: 0 });
  }
  return entry.id;
}

async function main() {
  const apiBase = process.env.SEED_API?.replace(/\/$/, '');
  assert(apiBase, 'Укажите SEED_API выделенного стенда.');
  let token;
  const api = async (method, path, body, headers = {}) => {
    const response = await fetch(`${apiBase}/api${path}`, {
      method,
      headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}), ...headers },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    const text = await response.text();
    if (!response.ok) throw new Error(`${method} ${path} → ${response.status} ${text.slice(0, 300)}`);
    return text ? JSON.parse(text) : null;
  };
  ({ accessToken: token } = await api('POST', '/auth/login', {
    email: process.env.SMOKE_EMAIL || 'admin@bhs.local', password: process.env.SMOKE_PASSWORD || 'Demo12345!',
  }));
  await seedSeats(api, process.env.SMOKE_USER_PASSWORD || 'Demo12345!');

  const sites = await api('GET', '/constructions');
  const site = sites.find(item => item.name === PLAN_SITE) ?? await api('POST', '/constructions', { name: PLAN_SITE });
  const constructionId = site.id;
  const sectionName = 'ЭОМ (Plan-29)';
  const section = site.sections?.find(item => item.name === sectionName)
    ?? await api('POST', `/constructions/${constructionId}/sections`, { name: sectionName });
  const { estimateId, revisionId } = await seedEstimates({ api, apiBase, token, constructionId, sectionId: section.id });
  const offerId = await seedOffer(api, constructionId, revisionId);
  const scheduleId = await seedSchedule(api, constructionId);
  console.log(`SMOKE_PLAN29_CONSTRUCTION_ID=${constructionId}\nSMOKE_PLAN29_ESTIMATE_ID=${estimateId}\n`
    + `SMOKE_PLAN29_REVISION_ID=${revisionId}\nSMOKE_PLAN29_OFFER_ID=${offerId}\nSMOKE_PLAN29_SCHEDULE_ID=${scheduleId}`);
}

if (import.meta.main) await main();
