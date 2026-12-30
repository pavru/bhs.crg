# Правила src/client

React 19, TypeScript, Vite, Radix UI, Tailwind v4, React Query. Monaco используется в редакторе
Typst-шаблонов. Используй Node из корневого `.nvmrc`. `package.json` клиента содержит `0.0.0`,
версию приложения UI читает из `/api/version`.

## Структура клиента

```text
client/                 — React SPA (Vite + Tailwind v4)
  src/
    features/<область>/ — экраны по областям: catalog, templates, document-sets, datasets, costs,
                          planning, tables, settings…
    shared/api/         — apiClient (axios + JWT), React Query hooks, types.ts
    shared/ui/          — библиотека компонентов MD3: экраны собираются только из неё (docs/UI.md)
    theme/              — тема MD3 (файлы пишет `npm run md3:theme`)
```

В клиенте `plan` также означает план документов. Модуль планирования использует `features/planning`
(#796). `workNav` обозначает рабочие пункты меню, а учёт работ обслуживает модуль `work`.

## Команды разработки

Из `src/client`:

```bash
npm run dev
npx tsc -b
npm test
npm run lint:ratchet
npm run ui:ratchet
npm run md3:migrate -- --check
```

Vite слушает порт 5173 и проксирует `/api` на 5000. Для доступа nginx из Docker запускай его с
`--host`. Камеру, геолокацию, service worker и работу за прокси проверяй по HTTPS в условиях
[стенда](../../deploy/AGENTS.md#стенды). `tsc -b` проверяет проекты, на которые ссылается корневой
`tsconfig`. Обычный `tsc --noEmit` на этом файле пропускает эти проекты.

## Интерфейс и храповики

- Экраны собирай из текущего `shared/ui`. Используй Material 3, цвета по ролям (`bg-primary`,
  `text-on-surface`), радиусы и тени по шкале. Источник темы — `src/theme/md3-theme.json`.
  Изменения темы генерирует `npm run md3:theme`. Правила — в [docs/UI.md](../../docs/UI.md).
- Для нового экрана, компонента или заметной переделки взаимодействия применяй
  [ui-mockups](../../.agents/skills/ui-mockups/SKILL.md). Добавляй примеры новых состояний в каталог.
  Запуск и происхождение макетов описаны в [docs/design/README.md](../../docs/design/README.md).
- При изменениях UI/UX локально проверяй затронутые сценарии через Playwright в Chromium и Firefox.
  Всегда проверяй, что затронутые экраны отображаются без визуальных дефектов.
  Если для задачи выбран макет, сверяй с ним затронутые экраны.
  Для PR используй только материалы прогона в Chromium. Прикладывай скриншоты ключевых состояний
  или результаты проверки поведения.
- `npm test` запускает Vitest. Тесты `*.test.ts` находятся рядом с кодом. Классы вне словаря MD3
  (`text-xs`, `rounded-2xl`, `bg-gray-500`, `rounded-[28px]`) проверяет
  `scripts/theme-classes.test.mjs` в составе этого прогона ([UI-82]).
- Храповики ограничивают рост накопленных нарушений. ESLint сверяет `eslint-baseline.json`.
  При уменьшении нарушений включи новый базовый уровень в тот же PR. `npm run lint:ratchet:update`
  меняет базовый уровень вручную. Для собственного компонента вместо `shared/ui` см.
  [docs/UI.md, «Кто сторожит»](../../docs/UI.md#кто-сторожит).
- За форматом, версиями и отказами REST обращайся к [правилам сервера](../server/AGENTS.md#rest-api).
