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
public static class ModuleTypeProjector
{
    public static async Task ProjectModuleTypesAsync(this IServiceProvider services, CancellationToken ct = default,
        ICollection<string>? restoreWarnings = null)
    {
        var registry = services.GetRequiredService<ModuleRegistry>();
        var mediator = services.GetRequiredService<IMediator>();
        var fieldTypes = services.GetService<FieldTypeDeclarations>() ?? ModuleFieldTypeDeclarations.Create(registry);
        var declarations = fieldTypes.Primitives.Cast<FieldTypeDeclaration>().Concat(fieldTypes.Enumerations)
            .Where(type => TypeOwner.IsCore(type.Module) || registry.IsEnabled(type.Module));
        await FieldTypeProjector.ProjectAsync(services.GetRequiredService<AppDbContext>(), declarations, ct);

        // Типы ЯДРА — первыми (issue #962). Порядок обязателен: тип модуля вправе опереться на тип
        // ядра (ТЗ CORE-30), и опора должна существовать к моменту проекции наследника. Обратной
        // зависимости не бывает — ядро о модулях не знает (CORE-2), — поэтому порядок здесь
        // односторонний и спорить с ним нечему.
        foreach (var core in CoreRecordTypes.All)
        {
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
                    continue;
                }
            }
            if (await mediator.Send(new ProjectModuleTypeCommand(core), ct) is null)
                // Не завели — и об этом надо сказать вслух, назвав ПРИЧИНУ. Молчание означало бы,
                // что типа в системе нет, а почему — не знает никто: администратор ищет его
                // в списке типов и не находит, а в журнале запуска ровно ничего.
                await LogSkipAsync(services, core, ct);
        }

        foreach (var spec in ModuleTypes(registry.Enabled))
        {
            // Пропуск типа модуля получает то же объяснение, что пропуск типа ядра (issue #1076).
            if (await mediator.Send(new ProjectModuleTypeCommand(spec), ct) is null)
                await LogSkipAsync(services, spec, ct, restoreWarnings);
        }
    }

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
            log.LogWarning(
                "Тип «{Code}» не заведён: тип с таким кодом уже есть — это «{Name}», и " +
                "принадлежит он не ядру. Проекция его не забирает: переименуйте код одного из двух " +
                "в редакторе типов — тип появится при следующем запуске.",
                spec.Code, foreign.Name);
            return;
        }

        var existing = all.FirstOrDefault(t => string.Equals(t.Code, spec.Code, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && ModuleTypeProjectionHandler.IncompatibleOpenDefinition(spec, existing))
        {
            log.LogWarning("Проекция типа «{Code}» отложена: этот код занят пользовательским типом «{Name}» " +
                "(вид {Kind}, носитель {Storage}). Переименуйте его в редакторе типов.",
                spec.Code, existing.Name, existing.Kind, existing.Storage);
            restoreWarnings?.Add($"Проекция типа «{spec.Code}» отложена: этот код занят пользовательским типом «{existing.Name}» " +
                $"(вид {existing.Kind}, носитель {existing.Storage}). Переименуйте его в редакторе типов.");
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

        if (ModuleTypeProjectionHandler.MissingTargetOf(spec, all) is { } target)
        {
            // Тип есть, а цели нет — это уже не «новая установка», а потеря: кто-то удалил тип, на
            // который ссылается поле этого типа. Поле осталось без цели: в форме оно не
            // нарисуется. Поэтому предупреждение, а не строчка в журнале наравне с прочими.
            if (all.Any(t => string.Equals(t.Code, spec.Code, StringComparison.OrdinalIgnoreCase)))
                log.LogWarning(
                    "Тип «{Code}» остался без {Target}, на который ссылается его поле: " +
                    "поле не нарисуется и не заполнится. Заведите тип-цель заново или укажите полю " +
                    "другую цель — до тех пор тип работает без этого поля.",
                    spec.Code, target);
            else
                log.LogInformation(
                    "Тип «{Code}» не заведён: нет {Target}, на который ссылается его " +
                    "поле. Так и должно быть на новой установке — тип появится, как только " +
                    "появится тип-цель.",
                    spec.Code, target);
            return;
        }

        if (ModuleTypeProjectionHandler.IncompatibleTargetOf(spec, all) is { } incompatible)
        {
            log.LogWarning("Проекция типа «{Code}» отложена: «{Target}» имеет несовместимый вид или владельца.",
                spec.Code, incompatible);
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
