# Дочерние changes

| Change | Пункты постановки | Зависимость | PR |
|---|---|---|---|
| [plan-estimate-mapping-01-work-groups](../archive/2026-12-07-plan-estimate-mapping-01-work-groups/proposal.md) | 3. Группы видов работ | Модель ONEC D6, без зависимости от OData | [#2264](https://github.com/pavru/bhs.crg/pull/2264) |
| [plan-estimate-mapping-02-work-assignments](../archive/2026-12-07-plan-estimate-mapping-02-work-assignments/proposal.md) | 1–2. Состав работ, основной вид, объёмы | Группы для фильтра по ветке. Модель назначений можно готовить параллельно | [#2272](https://github.com/pavru/bhs.crg/pull/2272) |
| [plan-estimate-mapping-03-material-key](../archive/2026-12-06-plan-estimate-mapping-03-material-key/proposal.md) | 5. Ключ группы и памяти | Независим | [#2254](https://github.com/pavru/bhs.crg/pull/2254) |
| [plan-estimate-mapping-04-material-workspace](../archive/2026-12-06-plan-estimate-mapping-04-material-workspace/proposal.md) | 4 и 6. Управление связями и просмотр встроенных ресурсов | Ключ материалов из 03 | [#2260](https://github.com/pavru/bhs.crg/pull/2260) |
| [plan-estimate-mapping-05-position-progress](../archive/2026-12-07-plan-estimate-mapping-05-position-progress/proposal.md) | 1. Выполнение исходной позиции по основному виду и ручная разноска факта | 02 и принятый факт Work | [#2280](https://github.com/pavru/bhs.crg/pull/2280) |

## 1. Согласование и реализация

- [x] 1.1 Зафиксировать правило выполнения исходной позиции, ручную разноску общего факта и вывод результата в карточке сметы. В 05 описаны две строки с одним основным видом и частичная разноска принятого объёма [PLAN-6.1] [WORK-57] [WORK-61].
- [x] 1.2 Проверить при приёмке разноску один в один [PLAN-9.1]. Самостоятельная строка и встроенный ресурс привязываются целиком к одной карточке каждый. При групповой правке исходное количество каждого вхождения сохраняется.
- [x] 1.3 Сверить детские changes с выбранными макетами, действующими спецификациями и ссылками на PR после реализации каждого.

## 2. Сквозная верификация

- [x] 2.1 Пройти ЛСР со строкой «монтаж металлоконструкций», явными метрами профиля, дополнительным видом, основным видом, двумя разделами стройки, самостоятельным материалом и повторяющимся встроенным ресурсом. Проверить график, отчёты, КП, «Плановые работы», материалы, повторный импорт и редакцию после фиксации.
- [x] 2.2 Проверить старую базу, сходимость исходных сумм и ресурсов, отсутствие повторного зачёта факта, денежные права и конфликты версий. Прогнать профильные `dotnet test BHS.CRG.Tests/BHS.CRG.Tests.csproj --filter …` из `src/server`, `npx tsc -b` и `npm run ui:ratchet` из `src/client`, `dotnet test BHS.CRG.Tests/BHS.CRG.Tests.csproj --filter FileSizeRatchet` и строгую проверку OpenSpec.

[Отчёт о сквозной верификации](verification.md).
