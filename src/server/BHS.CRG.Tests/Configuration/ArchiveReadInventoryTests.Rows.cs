using BHS.CRG.Tests.Integration;

namespace BHS.CRG.Tests.Configuration;

public partial class ArchiveReadInventoryTests
{
    /// <summary>
    /// Места чтения и решение у каждого. Ключ — «файл|строка кода»; причина обязательна у всех:
    /// перепись читают, чтобы понять замысел, а не чтобы убедиться, что она непустая.
    /// </summary>
    private static Dictionary<string, Row> CoreAndModuleReads() => WithOnecReads(new(StringComparer.Ordinal)
    {
        ["BHS.CRG.Api/Endpoints/Core/ConstructionEndpoints.cs|var counts = await objRepo.CountDocumentsInSetsAsync(setIds, ct);"] =
            Documents("счётчик документов комплекта").X(2),
        ["BHS.CRG.Api/Endpoints/Core/EmployeeEndpoints.cs|employees.AddRange(await m.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, CompositeTypeId: typeId), ct));"] =
            Shown("страница сотрудников — показ: архивная карточка на месте"),
        ["BHS.CRG.Api/Endpoints/Core/EmployeeEndpoints.cs|var entry = await m.Send(new GetCommonDataEntryQuery(id), ct);"] =
            Shown("карточка сотрудника по идентификатору: чтение, правка, удаление, архив — архивная тоже").X(4),
        ["BHS.CRG.Api/Endpoints/Core/EmployeeEndpoints.cs|var after = await fresh.ServiceProvider.GetRequiredService<IMediator>().Send(new GetCommonDataEntryQuery(id), ct);"] =
            Seen("новая версия карточки после архива — той самой, что только что отправили"),
        // ── Связь «учётная запись → сотрудник» (work-01) ──
        ["BHS.CRG.Api/Endpoints/Core/EmployeeAccountLinks.cs|var entry = await objects.GetByIdAsync(id, ct);"] =
            Seen("сотрудник, которого связывают или отвязывают: архивного связать нельзя (отказ archived), отвязать — можно"),
        ["BHS.CRG.Api/Endpoints/Core/EmployeeAccountLinks.cs|var name = await db.DomainObjects.AsNoTracking().Where(o => o.Id == otherEmployeeId)"] =
            Seen("имя сотрудника, которым занята учётная запись: архивный её тоже держит"),
        ["BHS.CRG.Api/Endpoints/Core/EmployeeAccountReads.cs|join o in db.DomainObjects.AsNoTracking() on a.EmployeeId equals o.Id"] =
            Seen("сотрудник по действующей связи: архивный тоже связан, /access несёт признак archived").X(2),
        ["BHS.CRG.Api/Endpoints/Core/EmployeeAccountReads.cs|var employees = await db.DomainObjects.AsNoTracking()"] =
            Choice("строки режима «Сопоставить» — выбор, кого связывать: архивных нет",
                nameof(EmployeeAccountLinkTests.Предложение_по_ФИО_одно_совпадение_два_и_только_занятое)),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeEndpoints.cs|var found = await m.Send(new ListCommonDataEntriesQuery(records, CompositeTypeId: typeId), ct);"] =
            ByPurpose("дверь видов работ: назначение называет клиент параметром purpose; без него — отказ", nameof(WorkTypeEndpointsTests.Список_двери_по_назначению_и_поиску)),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeEndpoints.cs|var entry = await m.Send(new GetCommonDataEntryQuery(id), ct);"] =
            Shown("вид работы по идентификатору: редактор и действия над ним, архивный — тоже"),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeEndpoints.cs|var unitRows = await m.Send(new ListCommonDataEntriesQuery(RecordsFor.Choice, CatalogScope.System,"] =
            Choice("для нового вида принимаются только действующие единицы из цели поля",
                nameof(BackupServiceTests.RestoredUnitRoots_KeepSavedReferencesAndTheQuickFormTarget)),
        ["BHS.CRG.Api/Endpoints/Core/OwnDoorTypes.cs|var matches = await m.Send(new CommonDataRefsByIdsQuery([.. families.Keys], [id]), ct);"] =
            Seen("из семьи ли со своей дверью запись для отказа общего адреса: архивный вид работы — тоже вид работы"),
        ["BHS.CRG.Api/Endpoints/Core/OwnDoorWrites.cs|var after = await fresh.ServiceProvider.GetRequiredService<IMediator>().Send(new GetCommonDataEntryQuery(id), ct);"] =
            Seen("новая версия записи после архива дверью видов работ или вариантов — той самой, что только что отправили"),
        // ── Дверь вариантов вида работ (work-06) ──
        ["BHS.CRG.Api/Endpoints/Core/WorkVariantEndpoints.cs|entries.AddRange(await m.Send(new ListCommonDataEntriesQuery(records, CompositeTypeId: typeId), ct));"] =
            ByPurpose("дверь вариантов: назначение называет клиент параметром purpose; без него — отказ", nameof(WorkVariantEndpointsTests.Список_двери_по_назначению)),
        ["BHS.CRG.Api/Endpoints/Core/WorkVariantEndpoints.cs|var entry = await m.Send(new GetCommonDataEntryQuery(id), ct);"] =
            Shown("вариант по идентификатору: редактор и действия над ним, архивный — тоже"),
        ["BHS.CRG.Api/Endpoints/Core/WorkVariantEndpoints.cs|var workType = await m.Send(new GetCommonDataEntryQuery(id), ct);"] =
            Seen("вид при заведении и возврате варианта: архивный находится и даёт отказ с полем (CORE-34.4)"),
        ["BHS.CRG.Api/Endpoints/Core/WorkVariantEndpoints.cs|same.AddRange((await m.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, CompositeTypeId: typeId), ct))"] =
            Shown("тёзки варианта в виде: живой — дубль, архивный — «есть в архиве», поэтому показом"),
        ["BHS.CRG.Api/Endpoints/Documents/SystemCatalogEndpoints.cs|var records = await mediator.Send(new ListCommonDataEntriesQuery("] =
            Shown("системный каталог сохраняет архивные записи для поиска и прямого открытия"),
        ["BHS.CRG.Api/Endpoints/Documents/ModuleCatalogEditors.cs|var id = typeId ?? (recordId is { } record ? (await mediator.Send(new GetCommonDataEntryQuery(record), ct))?.CompositeTypeId : null);"] =
            Seen("при выборе предметного пути проверяется тип архивной записи, как у действующей"),
        ["BHS.CRG.Api/Endpoints/Documents/CommonDataEndpoints.cs|return Results.Ok((await m.Send(new ListCommonDataEntriesQuery(records, parsedScope, scopeId, typeId)))"] =
            ByPurpose("назначение называет клиент параметром purpose; без него — отказ", nameof(ArchiveReadPurposeTests.Адрес_списка_требует_назначение_и_отвечает_по_нему)),
        ["BHS.CRG.Api/Endpoints/Documents/CommonDataEndpoints.cs|return Results.Ok((await m.Send(new ResolveCommonDataForScopeQuery(parsed.Value, scopeId, records, typeId, archivedOnly)))"] =
            ByPurpose("назначение называет клиент параметром purpose; без него — отказ", nameof(ArchiveReadPurposeTests.Адрес_списка_требует_назначение_и_отвечает_по_нему)),
        ["BHS.CRG.Api/Endpoints/Documents/CommonDataEndpoints.cs|return Results.Ok((await m.Send(new ResolveCommonDataForSetQuery(setId, records, typeId))).Select(Elide));"] =
            ByPurpose("назначение называет клиент параметром purpose; без него — отказ", nameof(ArchiveReadPurposeTests.Адрес_списка_требует_назначение_и_отвечает_по_нему)),
        ["BHS.CRG.Api/Endpoints/Documents/CommonDataEndpoints.cs|var entry = await m.Send(new GetCommonDataEntryQuery(id));"] =
            Shown("запись по идентификатору — редактору: признак в ответе"),
        ["BHS.CRG.Api/Endpoints/Documents/DocumentSetEndpoints.cs|var docs = await objRepo.GetSetDocumentsAsync(id, tracked: false, ct);"] =
            Documents("документы комплекта"),
        ["BHS.CRG.Api/Endpoints/Documents/DocumentSetEndpoints.cs|var docs = await objRepo.GetSetDocumentsAsync(setId, tracked: false, ct);"] =
            Documents("документы комплекта"),
        ["BHS.CRG.Api/Endpoints/Documents/PrintFormEndpoints.cs|var instance = await instanceRepo.GetByIdAsync(instanceId, ct);"] =
            Documents("документ по идентификатору"),
        ["BHS.CRG.Api/Modules/Ports/ModuleAcceptanceFieldsPort.cs|var rows = await db.DomainObjects.AsNoTracking()"] =
            ByPurpose("выбор ссылки в отчёте скрывает архивные записи; отдельный список архива показывает только их",
                nameof(WorkReportAcceptanceFieldsTests.Ссылки_выбираются_из_семьи_поля_в_охвате_отчёта_без_общих_прав)),
        ["BHS.CRG.Api/Modules/Ports/ModuleConstructionsPort.cs|join profile in db.DomainObjects.AsNoTracking() on site.ProfileObjectId equals (Guid?)profile.Id"] =
            Choice("адрес назначенной стройки читается только из действующего профиля",
                nameof(FieldReferenceSyncTests.Site_address_uses_tagged_profile_value_and_never_returns_other_profile_fields)),
        ["BHS.CRG.Api/Modules/Ports/ModuleCatalogPort.cs|entries.AddRange(await mediator.Send(new ListCommonDataEntriesQuery(records, null, null, id), ct));"] =
            ByPurpose("назначение называет модуль обязательным параметром порта", nameof(ArchiveReadPurposeTests.Порт_модулей_список_по_назначению_поиск_всегда_выбор_остальное_с_признаком)),
        ["BHS.CRG.Api/Modules/Ports/ModuleCatalogPort.cs|return Refs(await mediator.Send(new CommonDataRefsByIdsQuery([.. directory.Codes.Keys], ids), ct),"] =
            Shown("названия и запись по идентификаторам: то, что у модуля уже стоит"),
        ["BHS.CRG.Api/Modules/Ports/ModuleCatalogPort.cs|var byShown = await mediator.Send(new CommonDataRefsByIdsQuery([.. directory.Codes.Keys], extra), ct);"] =
            Choice("поиск порта по видимому сокращённому названию: архивные отсеиваются и идут числом",
                nameof(OrganizationShortNamePortTests.Поиск_находит_по_сокращённому_и_называет_полное_найденным_по_нему)),
        ["BHS.CRG.Api/Modules/Ports/ModuleCatalogPort.cs|var entry = await mediator.Send(new GetCommonDataEntryQuery(id), ct);"] =
            Shown("названия и запись по идентификаторам: то, что у модуля уже стоит"),
        ["BHS.CRG.Api/Modules/Ports/ModuleCatalogPort.cs|var found = await mediator.Send(new SearchCommonDataForChoiceQuery([.. directory.Codes.Keys], query, limit, onlyIds, exceptIds), ct);"] =
            Choice("поиск порта — всегда выбор", nameof(ArchiveReadPurposeTests.Порт_модулей_список_по_назначению_поиск_всегда_выбор_остальное_с_признаком)),
        ["BHS.CRG.Api/Modules/Ports/ModuleEmployeesPort.cs|var records = ids is null ? null : await mediator.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, Ids: ids), ct);"] =
            Shown("карточки указанных сотрудников, архивные сохраняются для проверки назначения и исторических ссылок"),
        ["BHS.CRG.Api/Modules/Ports/ModuleEmployeesPort.cs|var entries = byType?[typeId] ?? await mediator.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, CompositeTypeId: typeId), ct);"] =
            Shown("весь справочник сотрудников показом, с признаком: выбор порт отделяет сам — живые в выдаче, архивные числом (ModuleEmployeesPortTests)"),
        ["BHS.CRG.Api/Modules/Ports/ModuleUnitsPort.cs|return Units(await mediator.Send(new CommonDataRefsByIdsQuery([.. family.Keys], ids), ct));"] =
            Shown("единицы по идентификаторам: то, что у модуля уже стоит"),
        ["BHS.CRG.Api/Modules/Ports/ModuleUnitsPort.cs|var found = await mediator.Send(new SearchCommonDataForChoiceQuery(family, query, limit), ct);"] =
            Choice("поиск порта единиц — всегда выбор", nameof(ModuleWorkTypesPortTests.Порт_единиц_ищет_живые_а_архивную_помечает)),
        ["BHS.CRG.Api/Modules/Ports/ModuleWorkTypesPort.cs|: (await mediator.Send(new CommonDataRefsByIdsQuery([.. units], unitIds), ct))"] =
            Shown("название единицы вида работы — ссылка уже стоит, архивная единица названа тоже"),
        ["BHS.CRG.Api/Modules/Ports/ModuleWorkTypesPort.cs|entries.AddRange(await mediator.Send(new ListCommonDataEntriesQuery(RecordsFor.Display, CompositeTypeId: typeId), ct));"] =
            Shown("весь классификатор и все варианты показом, с признаком: выбор порт отделяет сам — живые в выдаче, архивные числом; " +
                  "архивный вариант — с признаком (ModuleWorkTypesPortTests)").X(2),
        ["BHS.CRG.Api/Modules/Ports/ModulePlanItemsPort.cs|: (await mediator.Send(new CommonDataRefsByIdsQuery([.. family.Keys], [.. ids.Distinct()]), ct))"] =
            Shown("вид работы и единица ключа позиции — с признаком архива, и архивная составляющая даёт отказ, а не позицию (CORE-34.4; ModulePlanItemsPortTests.Архивный_вид_работы_даёт_отказ_с_составляющей)"),
        ["BHS.CRG.Api/Modules/Ports/ModuleOwnCatalogPort.cs|var entries = await mediator.Send(new ListCommonDataEntriesQuery(records, null, null, type.Id), ct);"] =
            ByPurpose("свой справочник модуля: назначение называет модуль обязательным параметром порта", nameof(ArchiveReadPurposeTests.Свой_справочник_модуля_список_по_назначению)),
        ["BHS.CRG.Api/Modules/Ports/ModuleOwnCatalogPort.cs|var entry = await objects.GetByIdAsync(id, ct);"] =
            Shown("своя запись модуля по идентификатору — переименование и удаление"),

        ["BHS.CRG.Application/Documents/CommonDataBindingCheck.cs|return targets[entryId] = Guid.TryParse(entryId, out var g) ? await repo.GetByIdAsync(g, ct) : null;"] =
            Shown("сверка связки: цель по идентификатору, архивная получает статус archived"),
        ["BHS.CRG.Application/Documents/CommonDataBindingCheck.cs|var entry = await repo.GetByIdAsync(q.Id, ct) ?? throw new NotFoundException();"] =
            Seen("запись, чьи связки проверяют, — по идентификатору"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|var archived = await repo.GetByIdAsync(twin.Id, ct);"] =
            Seen("отказ «есть в архиве» при создании: название архивной записи для текста отказа"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|return await Db.Set<DomainObject>().AsNoTracking()"] =
            Shown("какие из стоящих в форме ссылок — в архиве: ответ и есть признак"),
        ["BHS.CRG.Application/Documents/CommonDataCard.cs|return ids.Count == 0 ? [] : (await objects.RefsAmongAsync(ids, ct)).ToDictionary(r => r.Id);"] =
            Seen("карточка записи (#1516): названия записей, на которые уже ссылаются её поля, — архивная с признаком"),
        ["BHS.CRG.Application/Documents/CommonDataCard.cs|if ((await objects.RefsAmongAsync([q.Id], ct)).FirstOrDefault() is not { } head"] =
            Seen("карточка записи (#1516): вид записи до чтения данных — показ, архивная с признаком"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.Card.cs|FROM domain_objects o WHERE o.\"Id\" = {{id}}"] =
            Seen("карточка записи (#1516): данные звена без содержимого картинок и таблиц — показ"),
        ["BHS.CRG.Modules.Costs/Endpoints/NomenclatureCardEndpoints.cs|throw await catalog.RefsAsync(CostsDirectories.Nomenclature, [id], ct) is null"] =
            Seen("карточка позиции: есть ли справочник вовсе — чтобы не назвать неназначенный «позицию удалили»"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.Card.cs|var found = await Db.Set<DomainObject>().AsNoTracking()"] =
            Seen("карточка записи (#1516): запись по идентификатору и её основы — показ, архивная с признаком"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.FieldValues.cs|var own = Db.Set<DomainObject>().AsNoTracking().Where(o =>"] =
            Shown("значения поля у записей вида (сопоставление по ИНН, issue #1077): назначение называет звавший, выбор архивные скрывает, показ отдаёт с признаком"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.FieldValues.cs|var bases = await Db.Set<DomainObject>().AsNoTracking().Where(o => wanted.Contains(o.Id))"] =
            Seen("основы наследников — по идентификатору из _baseRef: значение архивной основы у живой роли не пропадает"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|ownerId is { } id && await repo.GetByIdAsync(id, ct) is { } owner"] =
            Seen("вынос в общие данные: объект-источник читается ради стоявших в нём ссылок, архив ли он сам — не важно"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.BatchPurge.cs|await using var locked = await objects.ReadForUpdateAsync(ids, ct);"] =
            Service("пакетная очистка (#1245): названные записи удаляются, архивные тоже — человек назвал их сам"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.BatchPurge.cs|var found = await objects.RefsAmongAsync(ids, ct);"] =
            Service("предпросмотр пакетной очистки: названные записи, архивные с признаком"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.Purge.cs|await Db.Set<DomainObject>().AsNoTracking()"] =
            Service("готовый отбор пакетной очистки: действующие записи типа, не выбор значения"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.Purge.cs|return await Db.Set<DomainObject>().AsNoTracking()"] =
            Service("названные записи пакетной очистки — все, архивные с признаком; и идентификаторы записей типа " +
                    "перед снятием роли справочника — тоже все: ссылка на архивную запись держит так же").X(2),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|=> await objects.RefsByIdsAsync(q.TypeIds, q.Ids, ct);"] =
            Shown("названия уже стоящих ссылок"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|=> await objects.SearchForChoiceAsync(q.TypeIds, q.Search, q.Limit, ct, q.OnlyIds, q.ExceptIds);"] =
            Choice("кандидаты на выбор", nameof(ArchiveReadPurposeTests.Поиск_на_выбор_архив_не_отдаёт_но_называет_числом_а_по_идентификаторам_находит)),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|=> await repo.GetByIdAsync(q.Id, ct);"] =
            Shown("одна запись по идентификатору: признак несёт она сама"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|return await repo.FindAsync(e => e.Facet == null &&"] =
            ByPurpose("список уровня: отбор по назначению запроса", nameof(ArchiveReadPurposeTests.Список_уровня_скрывает_архив_в_выборе_и_показывает_в_показе)),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|var entry = await repo.GetByIdAsync(cmd.Id, ct) ?? throw new NotFoundException();"] =
            Seen("правка записи по идентификатору: архивную править можно"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|await using var locked = await objects.ReadForUpdateAsync([id], ct);"] =
            Seen("удаление записи по идентификатору, обычное и принудительное (issue #1187): архивную удалять можно"),
        ["BHS.CRG.Application/Documents/WorkPlanItemPurge.cs|var record = await records.GetByIdAsync(cmd.Id, ct) ?? throw new NotFoundException();"] =
            Seen("удаление позиций перечня (#1244): читаем исходную запись для проверки наличия и журнала, включая архивную"),
        ["BHS.CRG.Application/Documents/CommonDataHandlers.cs|var relevant = await repo.FindAsync(e => e.Facet == null &&"] =
            ByPurpose("списки комплекта и цепочки уровней: отбор по назначению запроса", nameof(ArchiveReadPurposeTests.Список_комплекта_скрывает_архив_в_выборе_и_показывает_в_показе), nameof(ArchiveReadPurposeTests.Список_цепочки_уровней_скрывает_архив_в_выборе_и_показывает_в_показе)).X(2),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|=> new ValueTask<DomainObject?>(objRepo.GetByIdAsync(q.Id, ct));"] =
            Documents("документ по идентификатору"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|return await objRepo.GetDocumentsInSetsAsync(setIds, ct);"] =
            Documents("документы комплекта"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var baseObj = await objRepo.GetByIdAsync(baseId, ct);"] =
            Seen("копирование запекает базовый экземпляр по сохранённой ссылке"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var docs = await objRepo.GetSetDocumentsAsync(cmd.DocumentSetId, tracked: false, ct);"] =
            Documents("документы комплекта"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var docs = await objRepo.GetSetDocumentsAsync(cmd.SetId, tracked: true, ct);"] =
            Documents("документы комплекта"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var docs = await objRepo.GetSetDocumentsAsync(setId, tracked: false, ct);"] =
            Documents("документы комплекта"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var docs = await objRepo.GetSetDocumentsAsync(targetSet.Id, tracked: false, ct);"] =
            Documents("документы комплекта").X(2),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var obj = await objRepo.GetByIdAsync(catId, ct);"] =
            Seen("перенос документа: разрешится ли СОХРАНЁННАЯ ссылка в новом месте; архивная цель на месте"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var obj = await objRepo.GetByIdAsync(cmd.Id, ct) ?? throw new NotFoundException();"] =
            Documents("документ по идентификатору").X(2),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var obj = await objRepo.GetByIdAsync(cmd.InstanceId, ct) ?? throw new NotFoundException();"] =
            Documents("документ по идентификатору").X(5),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var source = await objRepo.GetByIdAsync(cmd.InstanceId, ct) ?? throw new NotFoundException();"] =
            Documents("документ по идентификатору"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|var source = await objRepo.GetByIdAsync(sourceId, ct) ?? throw new NotFoundException();"] =
            Documents("документ по идентификатору"),
        ["BHS.CRG.Application/Documents/DocumentTypeHandlers.cs|await using (var rows = await objectRepo.ReadForUpdateAsync(o => typeIds.Contains(o.CompositeTypeId), ct))"] =
            Service("чтение под блокировкой строки для писателя-преобразователя: архивную запись переносят и чинят так же (issue #1232)"),
        ["BHS.CRG.Application/Documents/DocumentTypeHandlers.cs|await using var rows = await objectRepo.ReadForUpdateAsync("] =
            Service("чтение под блокировкой строки для писателя-преобразователя: архивную запись переносят и чинят так же (issue #1232)"),
        ["BHS.CRG.Application/Documents/DocumentSetHandlers.cs|await using var row = await objRepo.ReadForUpdateAsync([cmd.SourceId], ct);"] =
            Documents("документ комплекта под блокировкой строки — записей общих данных здесь нет (issue #1232)"),
        ["BHS.CRG.Application/Generation/GenerateDocumentHandler.cs|await using var row = await instanceRepo.ReadForUpdateAsync([instance.Id], ct);"] =
            Documents("документ комплекта под блокировкой строки — записей общих данных здесь нет (issue #1232)"),
        ["BHS.CRG.Api/Endpoints/Documents/PrintFormEndpoints.cs|await using var row = await objects.ReadForUpdateAsync([instance.Id], ct);"] =
            Documents("документ комплекта под блокировкой строки — записей общих данных здесь нет (issue #1232)"),
        ["BHS.CRG.Application/Documents/DocumentTypeHandlers.cs|var inst = await objectRepo.GetByIdAsync(q.InstanceId, ct)"] =
            Service("аудит типа и починка значений: архивные записи обязаны чиниться вместе с остальными"),
        ["BHS.CRG.Application/Documents/DocumentTypeHandlers.cs|var instances = (await objectRepo.FindAsync(o => typeIds.Contains(o.CompositeTypeId), ct)).ToList();"] =
            Service("аудит типа и починка значений: архивные записи обязаны чиниться вместе с остальными"),
        ["BHS.CRG.Application/Documents/DocumentTypeHandlers.cs|var objects = await objectRepo.FindAsync(o => o.CompositeTypeId == dt.Id, ct);"] =
            Seen("тип занят объектами и не удаляется: архивная запись держит тип так же, как живая"),
        ["BHS.CRG.Application/Documents/PlanHandlers.cs|var actual = await objects.CountReadyDocumentsByTypeAsync([q.SetId], ct);"] =
            Documents("готовые документы для плана"),
        ["BHS.CRG.Application/Documents/PlanHandlers.cs|var actual = await objects.CountReadyDocumentsByTypeAsync(setsWithPlan, ct);"] =
            Documents("готовые документы для плана"),
        ["BHS.CRG.Application/Documents/RecordArchiveCommands.cs|var entry = await repo.GetByIdAsync(cmd.Id, ct) ?? throw new NotFoundException();"] =
            Service("само действие «в архив / вернуть»: читает название и тип, признак меняет служба"),
        ["BHS.CRG.Application/Documents/RecordArchiveCommands.cs|var entry = await repo.GetByIdAsync(q.Id, ct);"] =
            Service("подсказка «можно ли предложить архив» к отказу в удалении"),
        ["BHS.CRG.Application/Generation/GenerateDocumentHandler.cs|var instance = await instanceRepo.GetByIdAsync(cmd.InstanceId, ct)"] =
            Documents("документ для генерации, предпросмотра и проверки — по идентификатору или типу"),
        ["BHS.CRG.Application/Generation/GetGenerationDebugBundle.cs|var instance = await instanceRepo.GetByIdAsync(q.InstanceId, ct);"] =
            Documents("документ для генерации, предпросмотра и проверки — по идентификатору или типу"),
        ["BHS.CRG.Application/Generation/InstanceResolutionValidator.cs|var instance = await instanceRepo.GetByIdAsync(instanceId, ct)"] =
            Documents("документ для генерации, предпросмотра и проверки — по идентификатору или типу"),
        ["BHS.CRG.Application/Generation/MigrateToPrefixedAddressing.cs|repin.AddRange((await instanceRepo.GetDocumentsOfTypeAsync(typeId, ct))"] =
            Documents("документ для генерации, предпросмотра и проверки — по идентификатору или типу"),
        ["BHS.CRG.Application/Generation/PreviewDocument.cs|var instance = await instanceRepo.GetByIdAsync(q.InstanceId, ct);"] =
            Documents("документ для генерации, предпросмотра и проверки — по идентификатору или типу"),
        ["BHS.CRG.Application/Objects/BaseRefReader.cs|: await objRepo.FindAsync(o => objectIds.Contains(o.Id), ct);"] =
            Seen("цепочка базовых экземпляров: сохранённая ссылка, архивная база продолжает отдавать данные"),
        ["BHS.CRG.Application/Objects/ScopeCascade.cs|var objects = await objRepo.FindAsync(o => o.ScopeId != null"] =
            Service("каскад удаления уровня: уходит всё, что на нём лежит"),
        ["BHS.CRG.Application/QualityDocs/QualitySetAudit.cs|var documents = await objects.GetSetDocumentsAsync(setId, tracked: false, ct);"] =
            Documents("документы комплекта"),
        ["BHS.CRG.Application/Resolution/ResolveObjectsBatch.cs|: (await repo.FindAsync(o => matched.Contains(o.Id), ct))"] =
            Shown("имена совпавших объектов после резолвера: признак архива едет в ответе, подставлять ли — решает экран"),
        ["BHS.CRG.Application/Templates/DocumentTemplateInvalidator.cs|var docs = await objRepo.GetDocumentsOfTypeAsync(documentTypeId, ct);"] =
            Documents("документы типа — сброс вывода при правке шаблона"),
        ["BHS.CRG.Application/Templates/DocumentTemplateInvalidator.cs|var docs = await objRepo.GetDocumentsOfTypeAsync(tpl.DocumentTypeId, ct);"] =
            Documents("документы типа — сброс вывода при правке шаблона"),
        ["BHS.CRG.Application/Templates/Handlers.cs|var docs = await objRepo.GetDocumentsOfTypeAsync(q.DocumentTypeId, ct);"] =
            Documents("документы типа — сброс вывода при правке шаблона"),
        ["BHS.CRG.Application/Templates/Handlers.cs|var docs = await objRepo.GetDocumentsOfTypeAsync(t.DocumentTypeId, ct);"] =
            Documents("документы типа — сброс вывода при правке шаблона"),
        ["BHS.CRG.Application/Templates/Handlers.cs|var pinned = (await objRepo.GetDocumentsOfTypeAsync(source.DocumentTypeId, ct))"] =
            Documents("документы типа — пересадка закреплённых на новую версию шаблона (#1923)"),

        ["BHS.CRG.Infrastructure/Backup/BackupService.InstanceIdentity.cs|document_facets, generated_files, domain_objects, dataset_files, dataset_sources,"] =
            Service("блокировка записи на время проверки чистоты назначения при продолжении из копии"),
        ["""BHS.CRG.Infrastructure/Backup/BackupService.InstanceIdentity.cs|OR EXISTS (SELECT 1 FROM domain_objects WHERE "ScopeLevel" <> 'System')"""] =
            Service("наличие проектных записей, включая архивные, запрещает смену UUID при восстановлении"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.Manifest.cs|? await db.DomainObjects.AsNoTracking().Include(o => o.Facet)"] =
            Documents("копия: документы"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.Manifest.cs|var commonDataEntries = await db.DomainObjects.AsNoTracking().Where(o => o.Facet == null"] =
            Shown("копия: все записи, признак — в записи манифеста"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.Restore.CommonData.cs|var existingIds = await db.DomainObjects.Select(e => e.Id).ToHashSetAsync(ct);"] =
            Service("восстановление копии: сверка идентификаторов"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.Restore.CommonData.cs|var presentIds = await db.DomainObjects"] =
            Service("восстановление копии: сверка идентификаторов"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.Restore.WorkPlan.cs|var objects = await db.DomainObjects.Select(x => x.Id).ToHashSetAsync(ct);"] =
            Service("восстановление копии: сверка идентификаторов"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.Restore.cs|var existing = await db.DomainObjects.Select(x => x.Id).ToHashSetAsync(ct);"] =
            Service("восстановление копии: сверка идентификаторов"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.Restore.cs|var ownerIds = await db.DomainObjects.Select(x => x.Id).ToHashSetAsync(ct);"] =
            Service("восстановление копии: сверка идентификаторов"),
        ["BHS.CRG.Infrastructure/DataFixups/ImageSizeToInstanceFixup.cs|var objects = await db.DomainObjects.ToListAsync(ct);"] =
            Service("разовая починка данных"),
        ["BHS.CRG.Infrastructure/DataSets/DataSetBindingService.cs|typeByDocument = await db.DomainObjects.AsNoTracking()"] =
            Documents("типы документов-владельцев привязок"),
        ["BHS.CRG.Infrastructure/DataSets/DataSetBindingService.cs|var owner = await db.DomainObjects.AsNoTracking().Include(o => o.Facet)"] =
            Seen("владелец привязки набора — по идентификатору"),
        ["BHS.CRG.Infrastructure/DataSets/DataSetBindingService.cs|var ownerIsDocument = await db.DomainObjects.AsNoTracking()"] =
            Seen("владелец привязки набора — по идентификатору"),
        ["BHS.CRG.Infrastructure/DataSets/DataSetSourceService.cs|typeByDocument = await db.DomainObjects.AsNoTracking()"] =
            Documents("типы документов-владельцев привязок"),
        ["BHS.CRG.Infrastructure/DataSets/DataSetSourceService.cs|var owners = await db.DomainObjects.AsNoTracking().Include(o => o.Facet)"] =
            Seen("кто пользуется источником: владельцы привязок по идентификаторам"),
        ["BHS.CRG.Infrastructure/DataSets/DomainObjectsProvider.cs|db.DomainObjects.AsNoTracking().Where(o => o.Facet == null &&"] =
            Shown("системный набор объектов: архивные на месте, колонка «ВАрхиве» — реестр выпущенного документа не меняется"),
        ["BHS.CRG.Infrastructure/DataSets/DomainObjectsProvider.cs|var batch = await db.DomainObjects.AsNoTracking().Include(o => o.Facet)"] =
            Seen("цепочка базовых экземпляров строк набора: сохранённые ссылки"),
        ["BHS.CRG.Infrastructure/DataSets/MaterializeByIdMode.cs|var docs = await db.DomainObjects.AsNoTracking()"] =
            Seen("подписи ссылок на ДОКУМЕНТЫ по идентификатору; запись общих данных здесь названа «не документ» при любом состоянии"),
        ["BHS.CRG.Infrastructure/DataSets/SetDocumentsProvider.cs|var documents = (await objects.GetSetDocumentsAsync(setId, tracked: false, ct))"] =
            Documents("документы — строки системного набора"),
        ["BHS.CRG.Infrastructure/DataSets/SubtreeDocumentsProvider.cs|var documents = await objects.GetDocumentsInSetsAsync([.. setById.Keys], ct);"] =
            Documents("документы — строки системного набора"),
        ["BHS.CRG.Infrastructure/Documents/SimilarityRecordsLoader.cs|await db.DomainObjects.AsNoTracking()"] =
            Seen("альтернативные имена записей для сверки похожих и подбора для строки бумаги: архивная позиция — " +
                 "тоже двойник, а подбор называет архивных числом"),
        ["BHS.CRG.Infrastructure/Documents/SimilarityRecordsLoader.cs|foreach (var bare in await db.DomainObjects.AsNoTracking()"] =
            Seen("записи вида без ключа идентичности для подбора по названию: архивная идёт числом, а не выбором"),
        ["BHS.CRG.Infrastructure/Documents/NomenclatureIntakeService.cs|var found = await db.DomainObjects.AsNoTracking()"] =
            Choice("записи на выбор в поле-ссылке новой позиции номенклатуры (единица измерения): архивной в выборе " +
                   "нет, и присланная мимо окна отвергается",
                nameof(NomenclatureIntakeTests.Архивная_единица_на_выбор_не_предлагается_и_не_принимается)),
        ["BHS.CRG.Infrastructure/Documents/DocumentSearchService.cs|FROM domain_objects o"] =
            Documents("поиск документов: соединение с фасетой"),
        ["BHS.CRG.Infrastructure/Email/DocumentSetEmailService.cs|var instance = await instanceRepo.GetByIdAsync(instanceId, ct) ?? throw new NotFoundException(\"Документ не найден.\");"] =
            Documents("документ по идентификатору"),
        ["BHS.CRG.Infrastructure/Generation/DataSetResolver.cs|typeByDocument = await db.DomainObjects.AsNoTracking()"] =
            Documents("типы документов-владельцев привязок"),
        ["BHS.CRG.Infrastructure/Generation/DocumentSetAssemblyService.cs|var included = (await objRepo.GetSetDocumentsAsync(setId, tracked: false, ct))"] =
            Documents("документы комплекта для сборки"),
        ["BHS.CRG.Infrastructure/Generation/DocumentSetAssemblyService.cs|var ordered = (await objRepo.GetSetDocumentsAsync(setId, tracked: false, ct))"] =
            Documents("документы комплекта для сборки"),
        ["BHS.CRG.Infrastructure/Generation/DomainSnapshotService.cs|var counts = await objects.CountDocumentsInSetsAsync(setIds, ct);"] =
            Documents("MCP: документы комплектов и их счётчики").X(2),
        ["BHS.CRG.Infrastructure/Generation/DomainSnapshotService.cs|var docs = await objects.GetSetDocumentsAsync(setId, tracked: false, ct);"] =
            Documents("MCP: документы комплектов и их счётчики"),
        ["BHS.CRG.Infrastructure/Generation/DomainSnapshotService.cs|var entries = await domainObjects.FindAsync(e => e.Facet == null"] =
            Shown("MCP: список записей каталога — архивные на месте, признак в ответе"),
        ["BHS.CRG.Infrastructure/Generation/DomainSnapshotService.cs|var entry = await domainObjects.GetByIdAsync(entryId, ct);"] =
            Shown("MCP: запись каталога по идентификатору — признак в ответе"),
        ["BHS.CRG.Infrastructure/Generation/DomainSnapshotService.cs|var found = await domainObjects.FindAsync(o => ids.Contains(o.Id), ct);"] =
            Documents("MCP: документы комплектов и их счётчики"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.QualityReferences.cs|var row = await db.DomainObjects.AsNoTracking().Where(o => o.Id == id)"] =
            Seen("генерация раскрывает указанную ссылку: архивная карточка сохраняет значения в документе"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.QualityReferences.cs|var rows = await db.DomainObjects.AsNoTracking().Where(row => ids.Contains(row.Id) && row.Facet == null)"] =
            Seen("привязка сертификатов читает подписи и типы уже указанных карточек, включая архивные"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.cs|var baseObj = await db.DomainObjects.AsNoTracking().FirstOrDefaultAsync(o => o.Id == baseId, ct);"] =
            Seen("генерация разрешает СОХРАНЁННЫЕ ссылки: документ с архивным поставщиком печатается как прежде, без пометки"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.cs|var baseObj = await db.DomainObjects.AsNoTracking().Include(o => o.Facet)"] =
            Seen("генерация разрешает СОХРАНЁННЫЕ ссылки: документ с архивным поставщиком печатается как прежде, без пометки"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.cs|var obj = await db.DomainObjects.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct);"] =
            Seen("генерация разрешает СОХРАНЁННЫЕ ссылки: документ с архивным поставщиком печатается как прежде, без пометки"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.cs|var obj = await db.DomainObjects.AsNoTracking().Include(o => o.Facet)"] =
            Seen("генерация разрешает СОХРАНЁННЫЕ ссылки: документ с архивным поставщиком печатается как прежде, без пометки"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.cs|var profileObj = await db.DomainObjects.AsNoTracking().FirstOrDefaultAsync("] =
            Seen("генерация разрешает СОХРАНЁННЫЕ ссылки: документ с архивным поставщиком печатается как прежде, без пометки"),
        ["BHS.CRG.Infrastructure/Generation/EntityResolver.cs|var refObj = await db.DomainObjects.AsNoTracking()"] =
            Seen("генерация разрешает СОХРАНЁННЫЕ ссылки: документ с архивным поставщиком печатается как прежде, без пометки"),
        ["BHS.CRG.Infrastructure/Generation/LevelProfileService.cs|if (currentFk is { } fk && await db.DomainObjects.AsNoTracking().AnyAsync(o => o.Id == fk, ct))"] =
            Seen("профиль уровня: жив ли уже назначенный"),
        ["BHS.CRG.Infrastructure/Generation/LevelProfileService.cs|var existing = await db.DomainObjects.FirstOrDefaultAsync("] =
            Choice("назначение профилем — выбор: архивная запись под профиль не берётся", "Под_профиль_уровня_архивная_запись_не_берётся"),
        ["BHS.CRG.Infrastructure/Generation/ObjectResolver.cs|var candidates = await db.DomainObjects.AsNoTracking()"] =
            Shown("резолвер «строка → объект»: находит и архивные, состояние в ответе, действующая побеждает архивную"),
        ["BHS.CRG.Infrastructure/Maintenance/ImageBlobMigration.cs|var blobSql = \"SELECT \\\"Id\\\" FROM domain_objects WHERE \\\"Data\\\"::text LIKE '%\\\"$type\\\": \\\"image\\\"%' OR \\\"Data\\\"::text LIKE '%\\\"$type\\\":\\\"image\\\"%'\";"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Maintenance/ImageBlobMigration.cs|await db.DomainObjects.AsNoTracking().Where(o => o.Id == id)"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Maintenance/ImageBlobMigration.cs|UPDATE domain_objects SET \"Data\" = {json}::jsonb, \"UpdatedAt\" = {DateTimeOffset.UtcNow}"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Maintenance/ImageBlobMigration.cs|var sql = \"SELECT \\\"Id\\\" FROM domain_objects WHERE \\\"Data\\\"::text LIKE '%data:image%'\";"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Maintenance/MaterialLabelBackfill.cs|foreach (var data in await db.DomainObjects.AsNoTracking().Select(o => o.Data).ToListAsync(ct))"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Maintenance/OrphanObjectCleanup.cs|SELECT count(*)::int AS \"Value\" FROM domain_objects"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Maintenance/OrphanObjectCleanup.cs|await db.DomainObjects.Where(o => objIds.Contains(o.Id)).ExecuteDeleteAsync(ct);"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Maintenance/OrphanObjectCleanup.cs|var objectIds = await db.DomainObjects"] =
            Service("обслуживание: перенос картинок, уборка сирот, разовые обходы"),
        ["BHS.CRG.Infrastructure/Persistence/Configurations/DomainObjectConfiguration.cs|b.ToTable(\"domain_objects\");"] =
            Service("объявление таблицы — не чтение"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|.SqlQuery<long>($\"\"\"SELECT xmin::text::bigint AS \"Value\" FROM domain_objects WHERE \"Id\" = {entry.Id} FOR UPDATE\"\"\")"] =
            Service("правка записи: версия строки читается под блокировкой, архивную запись правят так же (issue #1214)"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|.SqlQuery<Guid>($\"\"\"SELECT \"Id\" AS \"Value\" FROM domain_objects WHERE \"Id\" = ANY({wanted}) ORDER BY \"Id\" FOR NO KEY UPDATE\"\"\")"] =
            Service("чтение под блокировкой строки для писателя-преобразователя: архивную запись переносят и чинят так же (issue #1232)"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|var ids = await Db.Set<DomainObject>().Where(which).Select(o => o.Id).ToListAsync(ct);"] =
            Service("чтение под блокировкой строки для писателя-преобразователя: архивную запись переносят и чинят так же (issue #1232)"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|if (Db.Set<DomainObject>().Local.FindEntry(id) is { } entry)"] =
            Service("чтение под блокировкой строки для писателя-преобразователя: архивную запись переносят и чинят так же (issue #1232)"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|var objects = await Db.Set<DomainObject>()"] =
            Service("чтение под блокировкой строки для писателя-преобразователя: архивную запись переносят и чинят так же (issue #1232)"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|=> Db.Set<DomainObject>()"] =
            Seen("чтение по идентификатору: что делать с архивной, решает звавший"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|=> await Db.Set<DomainObject>()"] =
            Documents("документы комплектов и их счётчики").X(2),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|return await Db.Set<DomainObject>()"] =
            Shown("названия уже стоящих ссылок"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|var q = Db.Set<DomainObject>()"] =
            Documents("документы комплектов и их счётчики"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|var query = Db.Set<DomainObject>()"] =
            Choice("кандидаты на выбор", nameof(ArchiveReadPurposeTests.Поиск_на_выбор_архив_не_отдаёт_но_называет_числом_а_по_идентификаторам_находит)),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|var rows = await Db.Set<DomainObject>()"] =
            Documents("документы комплектов и их счётчики").X(2),
        ["BHS.CRG.Infrastructure/Persistence/FieldSuggestionReader.cs|FROM domain_objects d"] =
            Choice("окно подсказок поля (#1530): архивная запись не попадает в окно по частичному индексу",
                nameof(FieldSuggestionTests.Значение_архивной_записи_не_подсказывается)),
        ["BHS.CRG.Infrastructure/Persistence/FieldSuggestionReader.cs|FROM domain_objects o WHERE o.\"Id\" = w.\"Id\") AS \"Value\""] =
            Choice("значение поля подсказки — только у записей окна, а архивных в окне нет",
                nameof(FieldSuggestionTests.Значение_архивной_записи_не_подсказывается)),
        ["BHS.CRG.Infrastructure/Persistence/FieldSuggestionReader.Nested.cs|FROM domain_objects d"] =
            Choice("окно подсказок по строкам массивов (#1532): архивная запись-владелец не попадает в окно по частичному индексу",
                nameof(FieldSuggestionTests.Архив_и_наследованная_копия_строк_не_подсказывают)),
        ["BHS.CRG.Infrastructure/Persistence/FieldSuggestionReader.Nested.cs|FROM domain_objects o, unnest(b.\"Sizes\") s, jsonb_path_query(o.\"Data\", s::jsonpath) n"] =
            Choice("число строк массивов — только у записей окна, а архивных в окне нет",
                nameof(FieldSuggestionTests.Архив_и_наследованная_копия_строк_не_подсказывают)),
        ["BHS.CRG.Infrastructure/Persistence/FieldSuggestionReader.Nested.cs|FROM domain_objects o, unnest(w.\"Paths\") p, jsonb_path_query(o.\"Data\", p::jsonpath) v"] =
            Choice("значения строк массивов — только у записей окна, а архивных в окне нет",
                nameof(FieldSuggestionTests.Архив_и_наследованная_копия_строк_не_подсказывают)),
        ["BHS.CRG.Infrastructure/Persistence/MigrationCensus.cs|\"SELECT count(*) FROM domain_objects o WHERE o.\\\"ScopeId\\\" IS NOT NULL AND (\" +"] =
            Service("перепись перед миграцией"),
        ["BHS.CRG.Infrastructure/Persistence/MigrationCensus.cs|private const string Objects = \"domain_objects\";"] =
            Service("перепись перед миграцией"),
        ["BHS.CRG.Infrastructure/Persistence/ModuleLostReferenceScan.cs|return await db.DomainObjects.AsNoTracking()"] =
            Shown("состояние ссылки модуля: это и есть вопрос об архиве"),
        ["BHS.CRG.Infrastructure/Persistence/RecordArchive.cs|UPDATE domain_objects o"] =
            Service("сама служба архива"),
        ["BHS.CRG.Infrastructure/Persistence/RecordArchive.cs|db.DomainObjects.AsNoTracking().AnyAsync("] =
            Service("сама служба архива"),
        ["BHS.CRG.Infrastructure/Persistence/RecordArchive.cs|await db.DomainObjects"] =
            Service("сама служба архива"),
        ["BHS.CRG.Infrastructure/Persistence/RecordArchive.cs|db.DomainObjects"] =
            Service("сама служба архива"),
        ["BHS.CRG.Infrastructure/Persistence/RecordArchive.cs|var seen = await db.DomainObjects.AsNoTracking().Where(o => o.Id == id)"] =
            Service("сама служба архива"),
        ["BHS.CRG.Infrastructure/Persistence/RecordArchive.cs|var target = db.DomainObjects.Where(o => o.Id == id && o.Facet == null && (o.ArchivedAt != null) != archived);"] =
            Service("сама служба архива"),
        ["BHS.CRG.Infrastructure/Persistence/ReferenceIndex.cs|=> QueryAsync(Sql(\"domain_objects\", \"Data\"), ids, ct);"] =
            Seen("индекс ссылок: кто ссылается на запись; архивный держатель держит так же"),
        ["BHS.CRG.Infrastructure/Reconciliation/ProblemAttributionService.cs|: await db.DomainObjects.AsNoTracking()"] =
            Seen("владельцы привязок по идентификаторам: к какому уровню отнести находку"),

        ["BHS.CRG.Modules.Costs/Endpoints/AllocationMatrixEndpoints.cs|Existing = (await references.StatesAsync(ReferenceTarget.Record, articles, ct))"] =
            Seen("предпросмотр разноски: есть ли запись вовсе; архивная статья — на месте, признак несёт справочник статей"),
        ["BHS.CRG.Modules.Costs/Endpoints/AllocationPlaces.cs|await catalog.ListAsync(CostsRecordTypes.ArticleCode, RecordsFor.Display, ct) is { } entries"] =
            Shown("справочник статей: названия стоящих частей, проверка новой части и экран справочника — признак в ответе"),
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceSnapshots.cs|var records = await targets.StatesAsync(ReferenceTarget.Record,"] =
            Shown("состояние ссылок счёта и черновиков списка: «в архиве» у сторон, строк и частей разноски"),
        ["BHS.CRG.Modules.Costs/Endpoints/PaymentEndpoints.cs|? (await targets.StatesAsync(ReferenceTarget.Record, [id], ct))[id]"] =
            Seen("предпросмотр и запись оплаты проверяют уже выбранного поставщика: архивный допустим, потерянный мешает оплате"),
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceDesk.cs|: await catalog.RefsAsync(CostsDirectories.Organization, parties, ct);"] =
            Shown("названия сторон счёта — уже стоящих, признак рядом, из состояния ссылок; и поставщики двойников «того же файла» (COST-6.7) — признак в ответе, sameFile[].supplierArchived"),
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceSameFile.cs|: await catalog.RefsAsync(CostsDirectories.Organization, found.Suppliers, ct);"] =
            Shown("поставщики двойников «того же файла» (COST-6.7) — уже стоящие в счетах; признак в ответе — supplierArchived"),
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceDeletion.cs|supplier = (await catalog.RefsAsync(CostsDirectories.Organization, [id], CancellationToken.None))"] =
            Seen("название поставщика удалённого счёта — в запись журнала; стоял в счёте, архивный назван так же"),
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceListEndpoint.cs|var organizations = await catalog.ListAsync(CostsDirectories.Organization, RecordsFor.Display, ct);"] =
            Shown("реестр счетов: названия поставщиков уже заведённых счетов, признак значком"),
        ["BHS.CRG.Modules.Costs/Search/CostsRecordSearch.cs|(await catalog.ListAsync(CostsDirectories.Organization, RecordsFor.Display, ct))"] =
            Seen("поиск счетов палитры (shell-05): найден СЧЁТ, а не поставщик, и счёт архивного поставщика "
                 + "находится по его имени, как в реестре; признака у поставщика в карточке поиска нет — его там не показывают"),
        ["BHS.CRG.Modules.Costs/Search/CostsRecordSearch.cs|: (await catalog.RefsAsync(CostsDirectories.Organization, supplierIds, ct))"] =
            Seen("карточки уже стоящих записей (Недавние, shell-08): названия поставщиков найденных счетов; "
                 + "архивный назван так же, признака в карточке нет — его там не показывают"),
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceEndpoints.cs|var refs = await catalog.RefsAsync(CostsDirectories.Nomenclature, ids, ct);"] =
            Seen("названия позиций в стоящих строках счёта; признак строке даёт состояние ссылок"),
        ["BHS.CRG.Modules.Costs/Endpoints/PurchaseRequestEndpoints.cs|(await catalog.RefsAsync(CostsDirectories.Nomenclature, ids.Distinct().ToArray(), ct) ?? [])"] =
            Seen("названия позиций уже привязанных в заявке или смете; новую ссылку проверяет запись заявки"),
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceEndpoints.cs|var states = await targets.StatesAsync(ReferenceTarget.Record, [.. named.Select(p => p.Id!.Value)], ct);"] =
            Seen("новая сторона счёта: есть ли запись вовсе; архивную отвергает правило новых ссылок следом"),
        ["BHS.CRG.Modules.Plan/Data/EstimateRowReferences.cs|(await catalog.RefsAsync(FunctionalTag.RoleNomenclature, nomenclatureIds, ct))?.ToDictionary(r => r.Id, r => r.Archived)"] =
            Choice("новые материалы строк редакции сметы (plan-06): архивная позиция номенклатуры отвергается, запись другого вида — тоже",
                nameof(BHS.CRG.Tests.Plan.EstimateRowReferencesTests.Архивная_номенклатура_материала_отвергается)),
        ["BHS.CRG.Modules.Plan/Matching/LegacyResourceMatches.cs|: (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, targetIds, ct) ?? [])"] =
            Service("перенос прежних правил при запуске и восстановлении, архивные цели не переносятся"),
        ["BHS.CRG.Modules.Plan/Endpoints/RevisionMaterialsEndpoints.cs|: (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, targetIds, ct) ?? []);"] =
            Shown("сохранённые цели вхождений материала; признак архива передаётся в target.archived"),
        ["BHS.CRG.Modules.Plan/Matching/ResourceMatching.cs|var position = (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, [nomenclatureId], ct)"] =
            Choice("новая позиция материала сметы и перенацеливание запомненного ресурса (plan-08): архивная отвергается",
                nameof(BHS.CRG.Tests.Plan.ResourceMatchingTests.Архивная_позиция_материалу_не_ставится)),
        ["BHS.CRG.Modules.Plan/Offers/OfferDesk.cs|var refs = await catalog.RefsAsync(FunctionalTag.RoleOrganization, [id], ct)"] =
            Choice("новый заказчик КП (plan-13): архивная организация отвергается; прежний, оставленный как был, не проверяется",
                nameof(BHS.CRG.Tests.Plan.OfferEndpointsTests.Архивный_заказчик_не_выбирается)),
        ["BHS.CRG.Modules.Plan/Offers/OfferDesk.cs|var refs = await catalog.RefsAsync(FunctionalTag.RoleOrganization, wanted, ct);"] =
            Shown("названия уже стоящих заказчиков КП и списка КП (plan-13): признак в ответе — customer.archived"),
        ["BHS.CRG.Modules.Plan/Matching/RememberedRowMatcher.cs|var found = await catalog.RefsAsync(FunctionalTag.RoleNomenclature, ids, ct);"] =
            Choice("подстановка запомненного ресурса при импорте (plan-08): архивная позиция не подставляется, материал ждёт выбора",
                nameof(BHS.CRG.Tests.Plan.ResourceMatchingTests.Знакомый_ресурс_подставлен_с_пометкой_архивная_позиция_нет)),
        ["BHS.CRG.Modules.Plan/Endpoints/ResourceMatchEndpoints.cs|var position = (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, [match.NomenclatureId], ct) ?? [])"] =
            Choice("похожие для материала (plan-08): запомненное архивное названо отдельно, не на выбор — выбор даёт подбор ядра",
                nameof(BHS.CRG.Tests.Plan.ResourceMatchingTests.Знакомый_ресурс_подставлен_с_пометкой_архивная_позиция_нет)),
        ["BHS.CRG.Modules.Plan/Endpoints/NomenclatureSearchEndpoints.cs|var found = await catalog.SearchAsync(FunctionalTag.RoleNomenclature, query, Limit + 1, ct)"] =
            Choice("поиск позиции в окне материала сметы (plan-09): тот же поиск ядра, что у счетов, архивных нет, их число названо",
                nameof(BHS.CRG.Tests.Plan.ResourceMatchEndpointsTests.Поиск_номенклатуры_находит_живую_архивную_не_предлагает_и_закрыт_правом_правки)),
        ["BHS.CRG.Modules.Work/Endpoints/ReportEntryCatalog.cs|catalog.SearchAsync(FunctionalTag.RoleNomenclature, query, limit, ct);"] =
            Choice("номенклатура для строки отчёта (work-22): новые ссылки выбираются из действующих позиций",
                nameof(EntryReportEndpointsTests.Архивный_материал_виден_в_сохранённом_отчёте_и_отсутствует_в_выборе),
                nameof(WorkMaterialsHintTests.Field_device_without_office_account_gets_narrow_hints_only_for_its_assignment)),
        ["BHS.CRG.Modules.Work/Devices/FieldMaterialHints.cs|var refs = await catalog.RefsAsync(FunctionalTag.RoleNomenclature, wanted, ct);"] =
            Choice("полевые подсказки отпуска и сметы не предлагают архивную номенклатуру",
                nameof(WorkMaterialsHintTests.Field_device_without_office_account_gets_narrow_hints_only_for_its_assignment)),
        ["BHS.CRG.Modules.Work/Endpoints/ReportEntryCatalog.cs|var selected = ids.Length == 0 ? [] : await catalog.RefsAsync(FunctionalTag.RoleNomenclature, ids, ct) ?? [];"] =
            Shown("номенклатура сохранённых строк доступного отчёта (work-22): признак в selected[].archived"),
        ["BHS.CRG.Modules.Work/Unlisted/UnlistedBinding.cs|var found = await catalog.RefsAsync(FunctionalTag.RoleNomenclature, ids, ct) ?? [];"] =
            Choice("подтверждение новой ссылки текстового материала (MOB-05): архивная позиция и запись другого вида отвергаются",
                nameof(UnlistedReportBindingTests.Concurrent_binding_reopens_accepted_night_and_maps_colliding_ids_once)),
        ["BHS.CRG.Modules.Work/Unlisted/UnlistedLabels.cs|var materials = materialIds.Length == 0 ? [] : await catalog.RefsAsync(FunctionalTag.RoleNomenclature, materialIds, ct) ?? [];"] =
            Shown("названия сохранённых материалов в карточке и предпросмотре непривязанного отчёта (MOB-05)"),
        ["BHS.CRG.Modules.Work/Endpoints/MaterialHintChoices.cs|var search = await catalog.SearchAsync(Role, q, Limit + 1, ct, exceptIds: above);"] =
            Choice("подсказка материалов отчёта (work-26): из поиска архивные позиции исключены, их число приходит отдельно",
                nameof(WorkMaterialsHintWorkOnlyTests.Неполный_справочник_и_архив_обозначены)),
        ["BHS.CRG.Modules.Work/Endpoints/MaterialHintChoices.cs|: (await catalog.SearchAsync(Role, q, above.Length, ct, onlyIds: above))?.Items ?? [];"] =
            Choice("подсказка материалов отчёта (work-26): архивные позиции отпуска и сметы исключены из выбора",
                nameof(WorkMaterialsHintTests.Три_яруса_по_полному_ключу_без_повторов_и_количеств)),
        ["BHS.CRG.Modules.Plan/Endpoints/ResourceMatchListEndpoints.cs|: (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, [.. matches.Select(m => m.NomenclatureId).Distinct()], ct)"] =
            Shown("список запомненных ресурсов (plan-08): названия уже стоящих позиций, архивная помечена «archived»"),
        ["BHS.CRG.Modules.Costs/Endpoints/NewReferences.cs|if (await catalog.RefsAsync(typeCode, fresh, ct) is not { } found) return null;"] =
            Choice("правило новых ссылок модуля: сторона счёта, позиция строки счёта и накладной — архивная отвергается",
                nameof(InvoiceArchiveTests.Счёт_с_архивным_поставщиком_читается_и_правится_а_новым_поставщиком_архивный_не_ставится),
                nameof(InvoiceArchiveTests.Строка_счёта_с_архивной_позицией_остаётся_а_новая_строка_её_не_принимает),
                nameof(InvoiceArchiveTests.Накладная_стоявшую_архивную_позицию_держит_новую_не_принимает)),
        ["BHS.CRG.Modules.Costs/Endpoints/NomenclatureEndpoints.cs|var found = await catalog.SearchAsync(CostsDirectories.Nomenclature, query, Limit + 1, ct)"] =
            Choice("выбор позиции в строке счёта и накладной", nameof(ArchiveReadPurposeTests.Выбор_позиции_номенклатуры_в_счёте_архивную_не_предлагает)),
        ["BHS.CRG.Modules.Costs/Endpoints/NomenclatureCandidateEndpoints.cs|: (await catalog.RefsAsync(CostsDirectories.Nomenclature, positions, ct))?.ToDictionary(r => r.Id)"] =
            Choice("кандидаты окна выбора (#1515): чужой выбор архивной позиции кандидатом не идёт; своё запомненное " +
                   "архивное названо отдельно, не на выбор",
                nameof(NomenclatureIntakeTests.Своё_запомненное_в_архиве_названо_а_чужой_выбор_архивной_не_показан)),
        ["BHS.CRG.Modules.Costs/Endpoints/NomenclatureCandidateEndpoints.cs|ids.Count == 0 ? [] : (await catalog.RefsAsync(CostsDirectories.Organization, ids, ct) ?? [])"] =
            Shown("кандидаты окна выбора: название поставщика, уже выбиравшего позицию, — подпись причины, архивный назван так же"),
        ["BHS.CRG.Modules.Costs/Endpoints/SupplierMatchEndpoints.cs|var refs = await catalog.RefsAsync(CostsDirectories.Nomenclature, positions, ct);"] =
            Choice("подстановка запомненного в строку счёта: архивная позиция названа с причиной, но не подставляется",
                nameof(SupplierMatchTests.Архивная_позиция_не_подставляется_и_это_названо)),
        ["BHS.CRG.Modules.Costs/Endpoints/SupplierMatchListEndpoints.cs|var refs = await catalog.RefsAsync(typeCode, ids, ct);"] =
            Choice("список соответствий: названия уже стоящих поставщиков и позиций — с признаком архива; по той же " +
                   "записи судится НОВАЯ позиция соответствия — архивная отвергается",
                nameof(SupplierMatchListTests.Смена_позиции_требует_виденной_версии_пишет_журнал_и_меняет_подстановку)),
        ["BHS.CRG.Modules.Costs/Endpoints/SupplierTermsEndpoints.cs|var refs = await catalog.RefsAsync(CostsDirectories.Organization, ids, ct);"] =
            Choice("условия поставщиков (#1080): названия уже стоящих поставщиков — с признаком архива; по той же " +
                   "записи судятся НОВЫЕ условия — архивной организации они не заводятся",
                nameof(SupplierTermsTests.Новые_условия_архивной_или_несуществующей_организации_отказ)),
        ["BHS.CRG.Modules.Costs/Endpoints/OrganizationEndpoints.cs|var entries = await catalog.ListAsync(CostsDirectories.Organization, records, ct)"] =
            ByPurpose("организации для формы счёта: выбор скрывает архивные, показ отдаёт с признаком",
                nameof(InvoiceArchiveTests.Список_организаций_на_выбор_архивную_скрывает_а_на_показ_отдаёт_с_признаком)),
        ["BHS.CRG.Modules.Costs/Endpoints/SiteCostsEndpoints.cs|: (await catalog.ListAsync(CostsDirectories.Organization, RecordsFor.Display, ct))?.ToDictionary(o => o.Id, o => o.DisplayName) ?? [];"] =
            Seen("названия поставщиков уже заведённых счетов"),
        ["BHS.CRG.Modules.Costs/Endpoints/EstimateVsCostsReport.cs|var names = (await catalog.RefsAsync(CostsDirectories.Nomenclature, ids, ct) ?? [])"] =
            Seen("названия уже сохранённых материалов сметы и разноски, включая архивную номенклатуру"),
        ["BHS.CRG.Modules.Costs/Endpoints/WaybillEndpoints.cs|return (await catalog.RefsAsync(CostsDirectories.Nomenclature, ids, ct))"] =
            Shown("позиции стоящих строк накладной и перечня отпущенного: название и признак"),
        ["BHS.CRG.Modules.Costs/Tables/InvoiceTableRows.Prepare.cs|var organizations = await catalog.ListAsync(CostsDirectories.Organization, RecordsFor.Display, ct) ?? [];"] =
            Seen("названия поставщиков уже заведённых счетов"),
    });
}
