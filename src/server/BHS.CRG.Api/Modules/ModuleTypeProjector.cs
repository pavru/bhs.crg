using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Mediator;

namespace BHS.CRG.Api.Modules;

/// <summary>
/// Переводит объявления типов включённых модулей в слова ядра и проецирует их в схемы (issue #958,
/// ТЗ CORE-20.1, CORE-20.2).
///
/// <para>Живёт здесь, а не в ядре и не в модуле, потому что это ЕДИНСТВЕННЫЙ слой, знающий обоих:
/// проект контрактов модулей не ссылается ни на что наше, а слой приложения о модулях не знает
/// вовсе — на этом стоит правило «модуль знает ядро, ядро о модуле не знает» (ТЗ CORE-2).</para>
///
/// <para>⚠️ Проекция делается ЯДРОМ за модуль, а не самим модулем в <c>InitializeAsync</c>. Разница
/// не стилистическая: обязанность, оставленная модулю, выполняется ровно теми модулями, которые о
/// ней вспомнили, — и тип без скелета выглядел бы обычным типом заказчика, а не ошибкой.</para>
///
/// <para><b>Расхождение останавливает старт.</b> Исключение отсюда не ловится: приложение не
/// поднимается и называет, что не сошлось. Решение владельца 22.09.2026 — тот же приём, что у прав
/// модуля и у миграции справочников; тихая версия этого отказа кончается печатью, печатающей
/// пустоту.</para>
/// </summary>
public static class ModuleTypeProjector
{
    private const string PreviousWorkLineCode = "СтрокаРаботыСведения";

    private static readonly ModuleTypeSpec PreviousWorkType = CoreRecordTypes.WorkType with
    {
        Fields = [.. CoreRecordTypes.WorkType.Fields
            .Where(field => field.Key is not ("ПапкаВ1С" or "КатегорияВ1С" or CoreRecordTypes.OnecKey))
            .Select(field => field with { ReferenceOnly = false })],
    };

    public static async Task ProjectModuleTypesAsync(this IServiceProvider services, CancellationToken ct = default,
        ICollection<string>? restoreWarnings = null)
    {
        var registry = services.GetRequiredService<ModuleRegistry>();
        await new MaterialLinkHistory(services.GetRequiredService<AppDbContext>()).CaptureLegacyAsync(ct);
        var fieldTypes = services.GetService<FieldTypeDeclarations>() ?? ModuleFieldTypeDeclarations.Create(registry);
        var declarations = fieldTypes.Primitives.Cast<FieldTypeDeclaration>().Concat(fieldTypes.Enumerations)
            .Where(type => TypeOwner.IsCore(type.Module) || registry.IsEnabled(type.Module));
        await FieldTypeProjector.ProjectAsync(services.GetRequiredService<AppDbContext>(), declarations, ct);

        // Типы ЯДРА — первыми (issue #962). Порядок обязателен: тип модуля вправе опереться на тип
        // ядра (ТЗ CORE-30), и опора должна существовать к моменту проекции наследника. Обратной
        // зависимости не бывает — ядро о модулях не знает (CORE-2), — поэтому порядок здесь
        // односторонний и спорить с ним нечему.
        foreach (var core in CoreRecordTypes.All.TakeWhile(spec => spec != CoreRecordTypes.Unit))
            await ProjectCoreTypeAsync(services, core, restoreWarnings, ct);
        var moduleTypes = ModuleTypes(registry.Enabled);
        await ProjectCatalogsAsync(services, moduleTypes, restoreWarnings, ct);

        // Проекция справочников могла зафиксировать схему в отдельной области служб.
        await using var moduleScope = services.CreateAsyncScope();
        var moduleServices = moduleScope.ServiceProvider;
        var mediator = moduleServices.GetRequiredService<IMediator>();
        foreach (var spec in moduleTypes)
        {
            // Пропуск типа модуля получает то же объяснение, что пропуск типа ядра (issue #1076).
            if (await mediator.Send(new ProjectModuleTypeCommand(spec), ct) is null)
                await LogSkipAsync(moduleServices, spec, ct, restoreWarnings);
        }
    }

    private static async Task ProjectCoreTypeAsync(IServiceProvider services, ModuleTypeSpec core,
        ICollection<string>? restoreWarnings, CancellationToken ct)
    {
        var mediator = services.GetRequiredService<IMediator>();
        if (CoreCatalogProjectionHandler.Handles(core))
        {
            var preparation = await mediator.Send(new ProjectCoreCatalogCommand(core), ct);
            if (!preparation.NeedsCreation)
            {
                if (preparation.Reason is { } reason)
                {
                    services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ModuleTypeProjector))
                        .LogWarning("Справочник «{Code}» ожидает предварительной сверки: {Reason}", core.Code, reason);
                    restoreWarnings?.Add($"Справочник «{core.Code}» ожидает предварительной сверки: {reason}");
                }
                return;
            }
        }
        if (await mediator.Send(new ProjectModuleTypeCommand(core), ct) is null)
            await LogSkipAsync(services, core, ct);
    }

    private static async Task ProjectCatalogsAsync(IServiceProvider services, IReadOnlyList<ModuleTypeSpec> moduleTypes,
        ICollection<string>? restoreWarnings, CancellationToken ct)
    {
        var catalogs = CoreRecordTypes.All.SkipWhile(spec => spec != CoreRecordTypes.Unit).ToArray();
        var before = await services.GetRequiredService<IRepository<DocumentType>>().FindAsync(_ => true, ct);
        var previous = PreviousCatalogSpecs(moduleTypes);
        if (!previous.Any(spec => FindType(before, spec.Code) is not null))
        {
            foreach (var spec in catalogs) await ProjectCoreTypeAsync(services, spec, restoreWarnings, ct);
            return;
        }

        // Проекция может открыть старое объявление после создания цели или смены владельца.
        // Проверяем весь порядок 3.6.16 перед фиксацией, включая базы с имеющимися единицами.
        var tags = services.GetRequiredService<TagCatalog>();
        var beforeConflicts = ModuleTypeProjectionHandler.PreviousCatalogConflicts(previous, before, tags, before);
        if (await TryProjectAsync(catalogs) is not { } conflict) return;

        var reason = $"Проекция справочников ожидает сверки: "
            + $"после отката прежний проектор не сможет сохранить схему типа «{conflict.Code}». {conflict.Reason}";
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ModuleTypeProjector))
            .LogWarning("{Reason}", reason);
        restoreWarnings?.Add(reason);

        // Когда единиц не было, часть справочников может проецироваться без них. На базе с
        // единицами оставляем прежнюю схему семейства работ и пробуем только номенклатуру.
        if (FindType(before, CoreRecordTypes.UnitCode) is null
            && await TryProjectAsync(catalogs.Where(spec => spec != CoreRecordTypes.Unit)) is null)
            return;
        await TryProjectAsync([CoreRecordTypes.Nomenclature]);

        async Task<(string Code, string Reason)?> TryProjectAsync(IEnumerable<ModuleTypeSpec> specs)
        {
            await using var scope = services.CreateAsyncScope();
            var catalogServices = scope.ServiceProvider;
            await using var transaction = await catalogServices.GetRequiredService<AppDbContext>().Database.BeginTransactionAsync(ct);
            var warnings = new List<string>();
            foreach (var spec in specs) await ProjectCoreTypeAsync(catalogServices, spec, warnings, ct);
            var after = await catalogServices.GetRequiredService<IRepository<DocumentType>>().FindAsync(_ => true, ct);
            var conflicts = ModuleTypeProjectionHandler.PreviousCatalogConflicts(previous, after, tags, before)
                .Except(beforeConflicts).ToArray();
            if (conflicts.Length > 0)
            {
                await transaction.RollbackAsync(ct);
                return conflicts[0];
            }
            await transaction.CommitAsync(ct);
            foreach (var warning in warnings) restoreWarnings?.Add(warning);
            return null;
        }
    }

    private static DocumentType? FindType(IReadOnlyList<DocumentType> types, string code) =>
        types.FirstOrDefault(type => string.Equals(type.Code, code, StringComparison.OrdinalIgnoreCase));

    internal static ModuleTypeSpec[] PreviousCatalogSpecs(IReadOnlyList<ModuleTypeSpec> moduleTypes) =>
        [PreviousWorkType, CoreRecordTypes.WorkVariant,
            .. moduleTypes.Where(spec => spec.Module == "work" && spec.Code == PreviousWorkLineCode)];

    internal static IReadOnlyList<ModuleTypeSpec> ModuleTypes(IEnumerable<IAppModule> modules) =>
        [.. modules.SelectMany(module => module.RecordTypes.Select(type => Translate(module.Code, type)))];

    /// <summary>
    /// Почему тип не завёлся — словами и по фактам из базы.
    ///
    /// <para>⚠️ «Тип», а не «справочник»: с issue #1076 сюда приходят и типы модулей, а счёт на оплату
    /// справочником не является. Слово важно — это единственная диагностика, на которую отправляет
    /// отказ адресов счёта, и администратор, прочитавший «справочник „СчётНаОплату“», искал бы не то.</para>
    ///
    /// <para>По фактам из базы. Причин четыре: код занят чужим
    /// типом, занято имя, нет объявленного родителя, нет типа-цели поля. Спрашиваем базу ЗАНОВО, а
    /// не гадаем: сообщение, разошедшееся с действительностью, отправило бы администратора чинить
    /// не то.
    /// </summary>
    private static async Task LogSkipAsync(IServiceProvider services, ModuleTypeSpec spec, CancellationToken ct,
        ICollection<string>? restoreWarnings = null)
    {
        var all = await services.GetRequiredService<IRepository<DocumentType>>().GetAllAsync(ct);
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ModuleTypeProjector));

        if (ModuleTypeProjectionHandler.ForeignCodeHolder(spec, all) is { } foreign)
        {
            Report($"Тип «{spec.Code}» не заведён: этот код уже занят типом «{foreign.Name}» " +
                $"({TypeOwnershipRules.OwnerWords(foreign.Module)}). Переименуйте один из типов в редакторе.");
            return;
        }

        var existing = all.FirstOrDefault(t => string.Equals(t.Code, spec.Code, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && ModuleTypeProjectionHandler.IncompatibleOpenDefinition(spec, existing))
        {
            Report($"Проекция типа «{spec.Code}» отложена: этот код занят пользовательским типом «{existing.Name}» " +
                $"(вид {existing.Kind}, носитель {existing.Storage}). Переименуйте его в редакторе типов.");
            return;
        }

        if (ModuleTypeProjectionHandler.NameTakenBy(spec, all) is { } taken)
        {
            Report($"Тип «{spec.Code}» не заведён: имя «{spec.Name}» занято типом с кодом «{taken.Code}». " +
                "Переименуйте его в редакторе типов.");
            return;
        }

        if (spec.Parent is { Length: > 0 } parent
            && !all.Any(t => string.Equals(t.Code, parent, StringComparison.OrdinalIgnoreCase)))
        {
            Report($"Тип «{spec.Code}» не заведён: нет типа-родителя «{parent}». " +
                "На новой установке тип появится вместе с родителем.", expectedAtStartup: true);
            return;
        }

        // Если есть обе причины, после появления недостающего справочника несовместимость останется.
        if (ModuleTypeProjectionHandler.IncompatibleTargetOf(spec, all) is { } incompatible)
        {
            Report($"Проекция типа «{spec.Code}» отложена: «{incompatible}» имеет несовместимый вид или владельца.");
            return;
        }

        if (ModuleTypeProjectionHandler.MissingTargetOf(spec, all) is { } target)
        {
            // Тип есть, а цели нет — это уже не «новая установка», а потеря: кто-то удалил тип, на
            // который ссылается поле этого типа. Поле осталось без цели: в форме оно не
            // нарисуется. Поэтому предупреждение, а не строчка в журнале наравне с прочими.
            if (all.Any(t => string.Equals(t.Code, spec.Code, StringComparison.OrdinalIgnoreCase)))
                Report($"Тип «{spec.Code}» остался без {target}, на который ссылается его поле. " +
                    "Заведите тип-цель заново или укажите полю другую цель.");
            else
                Report($"Тип «{spec.Code}» не заведён: нет {target}, на который ссылается его поле. " +
                    "На новой установке тип появится вместе с целью.", expectedAtStartup: true);
            return;
        }

        // Сюда дорога есть: команда вернула «не завёл», а по базе причина не воспроизвелась —
        // значит она успела измениться либо пропуск случился по причине, о которой здесь не знают.
        // Молчать нельзя: типа в системе нет, и это единственное место, где это заметно.
        Report($"Тип «{spec.Code}» не заведён. Причину пропуска по базе установить не удалось.");

        void Report(string message, bool expectedAtStartup = false)
        {
            if (expectedAtStartup) log.LogInformation("{Reason}", message);
            else log.LogWarning("{Reason}", message);
            restoreWarnings?.Add(message);
        }
    }

    private static ModuleTypeSpec Translate(string moduleCode, ModuleRecordType declared) => new(
        moduleCode, declared.Code, declared.Name, Level(declared.Level),
        [.. declared.Fields.Select(f =>
            new ModuleFieldSpec(f.Key, f.Title, f.Type, f.Tags, f.Required, f.Locked, f.Target, f.TargetRole))],
        declared.Group, Kind(declared.Kind), Storage: Storage(declared.Storage),
        SkipWhenBlocked: declared.SkipWhenBlocked);

    /// <summary>Зеркало родов — тем же переключателем и по той же причине, что уровни (plan-06).</summary>
    internal static DocumentTypeKind Kind(ModuleTypeKind kind) => kind switch
    {
        ModuleTypeKind.Document => DocumentTypeKind.Document,
        ModuleTypeKind.Composite => DocumentTypeKind.Composite,
        _ => throw new InvalidOperationException(
            $"Неизвестный род типа «{kind}» — зеркало разошлось с доменным перечислением."),
    };

    /// <summary>
    /// Зеркало уровней. Переключатель, а не приведение по числу: значения совпадают по именам, и
    /// сверяет это сторож — но совпадение ПОРЯДКА никто не обещал, а приведение молча опиралось бы
    /// именно на него.
    /// </summary>
    internal static SchemaEditLevel Level(ModuleSchemaLevel level) => level switch
    {
        ModuleSchemaLevel.Open => SchemaEditLevel.Open,
        ModuleSchemaLevel.Extendable => SchemaEditLevel.Extendable,
        ModuleSchemaLevel.Closed => SchemaEditLevel.Closed,
        _ => throw new InvalidOperationException(
            $"Неизвестный уровень правки схемы «{level}» — зеркало разошлось с доменным перечислением."),
    };

    /// <summary>Зеркало носителей — тем же переключателем и по той же причине, что уровни (issue #1076).</summary>
    internal static TypeStorage Storage(ModuleStorage storage) => storage switch
    {
        ModuleStorage.SharedObject => TypeStorage.SharedObject,
        ModuleStorage.ModuleTable => TypeStorage.ModuleTable,
        _ => throw new InvalidOperationException(
            $"Неизвестный носитель данных «{storage}» — зеркало разошлось с доменным перечислением."),
    };
}
