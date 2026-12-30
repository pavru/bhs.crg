using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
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
public static partial class ModuleTypeProjector
{
    private const string PreviousWorkLineCode = "СтрокаРаботыСведения";

    private static ValueTask<DocumentType?> ProjectTypeAsync(IMediator mediator, ModuleTypeSpec spec, CancellationToken ct) =>
        mediator.Send(new ProjectModuleTypeCommand(spec, SkipUnchanged: true), ct);

    /// <summary>Порядок зависимых объявлений, который выполнялся в 3.6.16.</summary>
    public static IReadOnlyList<ModuleTypeSpec> PreviousCatalogSpecs(ModuleRegistry registry) =>
        [CoreRecordTypes.PreviousWorkType, CoreRecordTypes.WorkVariant,
            .. registry.Enabled.Where(module => module.Code == "work").SelectMany(module => module.RecordTypes
                .Where(type => type.Code == PreviousWorkLineCode)
                .Select(type => Translate(module.Code, type)))];

    public static async Task ProjectModuleTypesAsync(this IServiceProvider services, CancellationToken ct = default,
        ICollection<string>? warnings = null)
    {
        var db = services.GetRequiredService<AppDbContext>();
        await new MaterialLinkHistory(db).CaptureLegacyAsync(ct);
        var registry = services.GetRequiredService<ModuleRegistry>();
        var mediator = services.GetRequiredService<IMediator>();
        var fieldTypes = services.GetService<FieldTypeDeclarations>() ?? ModuleFieldTypeDeclarations.Create(registry);
        var declarations = fieldTypes.Primitives.Cast<FieldTypeDeclaration>().Concat(fieldTypes.Enumerations)
            .Where(type => TypeOwner.IsCore(type.Module) || registry.IsEnabled(type.Module));
        await FieldTypeProjector.ProjectAsync(db, declarations, ct);

        // Типы ЯДРА — первыми (issue #962). Порядок обязателен: тип модуля вправе опереться на тип
        // ядра (ТЗ CORE-30), и опора должна существовать к моменту проекции наследника. Обратной
        // зависимости не бывает — ядро о модулях не знает (CORE-2), — поэтому порядок здесь
        // односторонний и спорить с ним нечему.
        foreach (var core in CoreRecordTypes.All.TakeWhile(spec => spec != CoreRecordTypes.Unit))
            if (await mediator.Send(new ProjectModuleTypeCommand(core), ct) is null)
                // Не завели — и об этом надо сказать вслух, назвав ПРИЧИНУ. Молчание означало бы,
                // что типа в системе нет, а почему — не знает никто: администратор ищет его
                // в списке типов и не находит, а в журнале запуска ровно ничего.
                await LogSkipAsync(services, core, ct);

        await ProjectCatalogsAsync(services, warnings, ct);

        // После транзакции справочников прочитать их заново. Сведения строки входят в ту
        // транзакцию и при отказе не проецируются повторно за её пределами.
        await using var moduleScope = services.CreateAsyncScope();
        var moduleServices = moduleScope.ServiceProvider;
        var moduleMediator = moduleServices.GetRequiredService<IMediator>();
        foreach (var spec in ModuleTypes(registry.Enabled).Where(spec => !IsWorkLine(spec)))
            if (await moduleMediator.Send(new ProjectModuleTypeCommand(spec), ct) is null)
                await LogSkipAsync(moduleServices, spec, ct);
    }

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
        ICollection<string>? warnings = null)
    {
        var all = await services.GetRequiredService<IRepository<DocumentType>>().GetAllAsync(ct);
        ILogger log = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ModuleTypeProjector));
        if (warnings is not null) log = new RestoreWarningLogger(log, warnings);

        if (TypeOwner.IsCore(spec.Module) && CoreDirectories.IsSystemDirectory(spec.Code)
            && CoreDirectories.Root(all, spec.Code).Ambiguous)
        {
            log.LogWarning("Проекция «{Code}» отложена: найдено несколько вариантов написания кода корня.", spec.Code);
            return;
        }

        if (ModuleTypeProjectionHandler.ForeignCodeHolder(spec, all) is { } foreign)
        {
            log.LogWarning(
                "Тип «{Code}» не заведён: тип с таким кодом уже есть — это «{Name}», и " +
                "принадлежит он не ядру. Проекция его не забирает: переименуйте код одного из двух " +
                "в редакторе типов — тип появится при следующем запуске.",
                spec.Code, foreign.Name);
            return;
        }

        if (ModuleTypeProjectionHandler.IncompatibleOpenType(spec, all) is { } existing)
        {
            log.LogWarning("Проекция типа «{Code}» отложена: код занят пользовательским типом «{Name}» " +
                "(вид {Kind}, носитель {Storage}). Сохранённая схема остаётся в силе.",
                spec.Code, existing.Name, existing.Kind, existing.Storage);
            return;
        }

        if (ModuleTypeProjectionHandler.NameTakenBy(spec, all) is { } taken)
        {
            log.LogWarning(
                "Тип «{Code}» не заведён: имя «{Name}» занято типом с кодом «{TakenCode}». " +
                "Переименуйте его в редакторе типов — тип появится при следующем запуске. " +
                "Завести второй с тем же именем нельзя: после этого не сохранился бы ни один из двух.",
                spec.Code, spec.Name, taken.Code);
            return;
        }

        if (spec.Parent is { Length: > 0 } parent
            && !all.Any(t => string.Equals(t.Code, parent, StringComparison.OrdinalIgnoreCase)))
        {
            log.LogInformation(
                "Тип «{Code}» не заведён: нет типа-родителя «{Parent}». Так и должно быть на " +
                "новой установке — тип появится, как только появится родитель.",
                spec.Code, parent);
            return;
        }

        if (ModuleTypeProjectionHandler.IncompatibleTargetOf(spec, all) is { } incompatible)
        {
            log.LogWarning("Проекция типа «{Code}» отложена: цель «{Name}» имеет несовместимый вид или владельца.",
                spec.Code, incompatible);
            return;
        }

        if (ModuleTypeProjectionHandler.MissingTargetOf(spec, all) is { } reason)
        {
            // Для существующего типа пропуск проекции оставляет в силе сохранённую схему.
            if (all.Any(t => string.Equals(t.Code, spec.Code, StringComparison.OrdinalIgnoreCase)))
                log.LogWarning(
                    "Тип «{Code}»: проекция отложена, так как {Reason}. Сохранённая схема остаётся в силе.",
                    spec.Code, reason);
            else
                log.LogInformation(
                    "Тип «{Code}» не заведён, так как {Reason}. На новой установке тип появится, " +
                    "как только будет доступна цель поля.",
                    spec.Code, reason);
            return;
        }

        // Сюда дорога есть: команда вернула «не завёл», а по базе причина не воспроизвелась —
        // значит она успела измениться либо пропуск случился по причине, о которой здесь не знают.
        // Молчать нельзя: типа в системе нет, и это единственное место, где это заметно.
        log.LogWarning(
            "Тип «{Code}» не заведён, а причину по базе установить не удалось. Сообщите о " +
            "находке: пропуск без объяснения — это отсутствующая запись, которую никто не искал.",
            spec.Code);
    }

    private sealed class RestoreWarningLogger(ILogger logger, ICollection<string> warnings) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => logger.BeginScope(state);
        public bool IsEnabled(LogLevel level) => logger.IsEnabled(level);

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            logger.Log(level, id, state, exception, formatter);
            warnings.Add(formatter(state, exception));
        }
    }

    private static bool IsWorkLine(ModuleTypeSpec spec) => spec.Module == "work" && spec.Code == PreviousWorkLineCode;

    internal static IReadOnlyList<ModuleTypeSpec> ModuleTypes(IEnumerable<IAppModule> modules) =>
        [.. modules.SelectMany(module => module.RecordTypes.Select(type => Translate(module.Code, type)))];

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
