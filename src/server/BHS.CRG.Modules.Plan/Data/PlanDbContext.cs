using System.Globalization;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Data;
using BHS.CRG.Modules.Plan.Calendars;
using BHS.CRG.Modules.Plan.Distribution;
using BHS.CRG.Modules.Plan.PositionProgress;
using BHS.CRG.Modules.Plan.Schedules;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Modules.Plan.Data;

/// <summary>
/// Контекст модуля «Планирование»: схема <c>plan</c>, свой набор миграций, своя история (change
/// <c>plan-01-skeleton</c>, ТЗ CORE-4, D1 зонтика <c>plan-00-epic</c>).
///
/// <para>Первые таблицы — смета, её редакции, строки и ресурсы строк (change <c>plan-06-estimate-model</c>):
/// они приехали вместе с адресами, которые их читают, а не раньше них. Раскладка —
/// <see cref="EstimateModel" />.</para>
///
/// <para>Начальная миграция при этом не пустая по смыслу: она создаёт саму схему и историю миграций
/// модуля в ней — то, что включается на чистой и на рабочей базе и переживает выключение модуля.</para>
///
/// <para><b>Отказы базы — словами сметы, одним местом</b>: проигравшая одновременной запись, удаление
/// действующей редакции и сметы с редакциями, повтор номера редакции. Адресов, которые пишут смету,
/// несколько, и забыть перевод у одного из них значило бы ответить человеку 500 о ситуации, которая
/// ошибкой сервера не является.</para>
/// </summary>
public sealed class PlanDbContext(DbContextOptions<PlanDbContext> options) : ModuleDbContext(options)
{
    /// <summary>Имя схемы. То же, что объявлено модулем (<c>PlanModule.Schema</c>) — ядро сверяет.</summary>
    public const string SchemaName = "plan";

    /// <summary>Имя таблицы истории миграций — то же, что у EF по умолчанию; своё только место.</summary>
    public const string HistoryTableName = "__EFMigrationsHistory";

    /// <summary>Имя теневого свойства с версией строки — системной колонки <c>xmin</c>, как у счёта.</summary>
    internal const string RowVersion = "RowVersion";

    /// <summary>Внешний ключ «действующая редакция сметы» — по нему узнаётся отказ удалить действующую.</summary>
    internal const string CurrentRevisionKey = "fk_estimates_current_revision";

    /// <summary>Внешний ключ «редакция → смета» — по нему узнаётся отказ удалить смету с редакциями.</summary>
    internal const string RevisionEstimateKey = "fk_estimate_revisions_estimate";

    /// <summary>Единственность номера редакции в смете.</summary>
    internal const string RevisionNumberKey = "ix_estimate_revisions_estimate_number";

    /// <summary>Единственность ключа импорта у редакции: из одного импорта — одна редакция (<c>plan-07</c>).</summary>
    internal const string RevisionImportKey = "ix_estimate_revisions_import_key";

    /// <summary>Единственность ключа запомненного шифра (<c>plan-08</c>): проигравшее одновременное запоминание
    /// получает отказ здесь и повторяет, перечитав.</summary>
    internal const string RateMatchKey = "ux_rate_matches_key";

    /// <summary>Единственность ключа запомненного ресурса (<c>plan-08</c>) — тем же правилом.</summary>
    internal const string ResourceMatchKey = "ux_resource_matches_key";

    /// <summary>Единственность номера КП в году (<c>plan-13</c>): проигравшее одновременное заведение повторяет.</summary>
    internal const string OfferNumberKey = "ux_offers_year_sequence";

    /// <summary>Единственность того же номера строкой: база может назвать любой из двух индексов.</summary>
    internal const string OfferFormattedNumberKey = "ux_offers_number";

    /// <summary>Внешний ключ «КП → редакция-источник» (<c>plan-13</c>).</summary>
    internal const string OfferRevisionKey = "fk_offers_revision";

    protected override string Schema => SchemaName;

    public DbSet<Estimate> Estimates => Set<Estimate>();

    public DbSet<EstimateRevision> EstimateRevisions => Set<EstimateRevision>();
    internal DbSet<Schedule> Schedules => Set<Schedule>();
    internal DbSet<ScheduleWork> ScheduleWorks => Set<ScheduleWork>();
    internal DbSet<ScheduleWorkAssignee> ScheduleWorkAssignees => Set<ScheduleWorkAssignee>();
    internal DbSet<ScheduleLink> ScheduleLinks => Set<ScheduleLink>();
    internal DbSet<ScheduleWorkHistory> DeletedScheduleWorks => Set<ScheduleWorkHistory>();
    internal DbSet<PositionFactAllocation> PositionFactAllocations => Set<PositionFactAllocation>();
    internal string VersionOf(Schedule schedule) => Version(schedule);
    internal string VersionOf(ScheduleWork work) => Version(work);
    internal string VersionOf(ScheduleLink link) => Version(link);

    // Распределение и построение берут один замок; правка сопоставления обновляет ту же строку редакции.
    internal Task LockRevisionAsync(Guid id, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"SELECT id FROM plan.estimate_revisions WHERE id = {id} FOR UPDATE", ct);

    internal Task LockScheduleSiteAsync(Guid constructionId, CancellationToken ct)
    {
        var key = $"plan:schedules:{constructionId}";
        return Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    /// <summary>
    /// Строки редакций. ⚠️ Строки для СУММ плана читаются только через <see cref="PlanRows.Current" />:
    /// план стройки — сумма действующих редакций, и прямое чтение отсюда удвоило бы объём дополнительной
    /// сметой или прежней редакцией. Стережёт <c>PlanRowsInventoryTests</c>.
    /// </summary>
    public DbSet<EstimateRow> EstimateRows => Set<EstimateRow>();

    internal DbSet<EstimateWorkAssignment> EstimateWorkAssignments => Set<EstimateWorkAssignment>();

    public DbSet<EstimateRowMaterial> EstimateRowMaterials => Set<EstimateRowMaterial>();

    public DbSet<EstimateRowLabor> EstimateRowLabor => Set<EstimateRowLabor>();

    /// <summary>Импорты файлов ГРАНД-Сметы — до решения человека и отчётом созданной редакции (<c>plan-07</c>).</summary>
    public DbSet<EstimateImport> EstimateImports => Set<EstimateImport>();

    /// <summary>Запомненные сопоставления шифров расценок (<c>plan-08</c>).</summary>
    public DbSet<RateMatch> RateMatches => Set<RateMatch>();

    /// <summary>Версия запомненного сопоставления — её называют «перенацелить» и «забыть» из списка.</summary>
    public string VersionOf(RateMatch match) => Version(match);

    /// <summary>Запомненные сопоставления ресурсов с номенклатурой (<c>plan-08</c>).</summary>
    public DbSet<ResourceMatch> ResourceMatches => Set<ResourceMatch>();

    /// <summary>Версия запомненного ресурса — её называют «перенацелить» и «забыть» из списка.</summary>
    public string VersionOf(ResourceMatch match) => Version(match);

    /// <summary>Версия записи импорта — её называют создание редакции и отмена импорта.</summary>
    public string VersionOf(EstimateImport import) => Version(import);

    /// <summary>Заголовки распределения редакций (<c>plan-10</c>): версия, автор и момент правки, источник переноса.</summary>
    public DbSet<RevisionDistribution> RevisionDistributions => Set<RevisionDistribution>();

    /// <summary>Правила «раздел ЛСР → цель» (<c>plan-10</c>).</summary>
    public DbSet<DistributionRule> DistributionRules => Set<DistributionRule>();

    /// <summary>Части строк на разделах стройки — исключения из правила (<c>plan-10</c>).</summary>
    public DbSet<DistributionPart> DistributionParts => Set<DistributionPart>();

    /// <summary>Отчёт переноса распределения у новой редакции (<c>plan-10</c>).</summary>
    public DbSet<CarryOverItem> CarryOverItems => Set<CarryOverItem>();

    /// <summary>Конъюнктурные анализы — приложения к смете (<c>plan-11</c>).</summary>
    public DbSet<ConjunctureAnalysis> ConjunctureAnalyses => Set<ConjunctureAnalysis>();

    public DbSet<ConjunctureItem> ConjunctureItems => Set<ConjunctureItem>();

    public DbSet<ConjunctureOffer> ConjunctureOffers => Set<ConjunctureOffer>();

    /// <summary>Ведомости объёмов работ — приложения к смете (<c>plan-11</c>, решение В-7 (а)).</summary>
    public DbSet<VolumeStatement> VolumeStatements => Set<VolumeStatement>();

    public DbSet<VolumeStatementLine> VolumeStatementLines => Set<VolumeStatementLine>();

    /// <summary>Коммерческие предложения (<c>plan-13</c>): шапка, строки, наценки разделов ЛСР.</summary>
    public DbSet<Offer> Offers => Set<Offer>();

    public DbSet<OfferLine> OfferLines => Set<OfferLine>();

    public DbSet<OfferSectionMarkup> OfferSectionMarkups => Set<OfferSectionMarkup>();

    public DbSet<OfferVersion> OfferVersions => Set<OfferVersion>();
    public DbSet<PriceListEntry> PriceListEntries => Set<PriceListEntry>();

    public string VersionOf(PriceListEntry entry) => Version(entry);

    /// <summary>Версия КП — её называет каждая правка (<c>If-Match</c>).</summary>
    public string VersionOf(Offer offer) => Version(offer);

    /// <summary>Версия приложения к смете — её называет удаление.</summary>
    public string VersionOf(EstimateAttachment attachment) => Version(attachment);

    /// <summary>Версия распределения редакции; заголовка ещё нет — <see cref="RevisionDistribution.FirstVersion" />.</summary>
    public string VersionOf(RevisionDistribution? head) => head is null ? RevisionDistribution.FirstVersion : Version(head);

    /// <summary>
    /// Настройка контекста — одна на всех, кто его создаёт: приложение (<c>PlanModule.RegisterServices</c>)
    /// и <c>dotnet ef</c> через <see cref="PlanDbContextFactory" />.
    ///
    /// <para>⚠️ История миграций названа ЯВНО, вместе со схемой. Без этого EF кладёт её в <c>public</c>,
    /// в одну таблицу с историей ядра, — и обновление ядра встретило бы там чужие миграции (подробно —
    /// у <c>CostsDbContext.Configure</c>).</para>
    /// </summary>
    public static void Configure(DbContextOptionsBuilder options, string? connectionString) =>
        options.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(HistoryTableName, SchemaName));

    /// <summary>
    /// Версия сметы, как её знает контекст: после сохранения — новая. Отдаётся наружу полем
    /// <c>version</c> и возвращается правкой заголовком <c>If-Match</c>.
    /// </summary>
    public string VersionOf(Estimate estimate) => Version(estimate);

    /// <summary>Версия редакции — её называет удаление редакции.</summary>
    public string VersionOf(EstimateRevision revision) => Version(revision);

    private string Version(object entity) =>
        ((uint)Entry(entity).Property(RowVersion).CurrentValue!).ToString(CultureInfo.InvariantCulture);

    internal string VersionOf(CalendarYear year) => Version(year);
    internal string VersionOf(ConstructionCalendar calendar) => Version(calendar);

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
        }
        catch (DbUpdateException e) when (Refusal(e) is { } refusal)
        {
            throw refusal;
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (DbUpdateException e) when (Refusal(e) is { } refusal)
        {
            throw refusal;
        }
    }

    /// <summary>
    /// Отказ базы словами сметы; <c>null</c> — отказ не наш, пусть идёт как есть.
    ///
    /// <para>⚠️ Один внешний ключ отказывает с двух сторон: удаление того, на что ссылаются, и запись
    /// ссылки на то, чего уже нет. Слова выбираются по тому, ЧТО делала эта фиксация (удаляла ли она
    /// редакцию или смету), а не по одному имени ключа: иначе сделавший редакцию действующей прочитал бы
    /// «редакцию нельзя удалить», хотя ничего не удалял.</para>
    /// </summary>
    private ConflictException? Refusal(DbUpdateException e)
    {
        if ((e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is CalendarYear or CalendarDay)) ||
            e.InnerException is PostgresException { ConstraintName: CalendarModel.YearKey or CalendarModel.DaysKey })
            return new ConflictException("Год тем временем изменили. Перечитайте календарь компании и повторите.", e);
        if ((e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is ConstructionCalendar or ConstructionCalendarDay)) ||
            e.InnerException is PostgresException { ConstraintName: CalendarModel.ConstructionKey or CalendarModel.ConstructionDaysKey })
            return new ConflictException("Календарь стройки тем временем изменили. Перечитайте его и повторите.", e);
        if ((e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is PriceListEntry)) ||
            e.InnerException is PostgresException { ConstraintName: PriceListEntry.DateKey })
            return new ConflictException("Цену на эту дату тем временем изменили. Перечитайте прайс-лист и повторите.", e);
        if (e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is EstimateImport))
            return new ConflictException(
                "Импорт тем временем изменили — разбор завершился, импорт отменили или из него создали редакцию в " +
                "другой вкладке. Перечитайте отчёт импорта и повторите.", e);
        // Распределение — своей версией (plan-10): звавший перечитает заголовок и назовёт, кто его изменил.
        if (e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is RevisionDistribution))
            return new DistributionRaceException(e);
        if (e.InnerException is PostgresException { ConstraintName: { } key } && DistributionModel.RaceKeys.Contains(key))
            return new DistributionRaceException(e);
        if (e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is EstimateAttachment))
            return new ConflictException(
                "Приложение к смете тем временем удалили в другой вкладке. Перечитайте приложения сметы.", e);
        if (e.InnerException is PostgresException { ConstraintName: AttachmentModel.ConjunctureImportKey or AttachmentModel.VolumeImportKey })
            return new ConflictException(
                "Из этого импорта приложение уже заведено — в другой вкладке или повторным нажатием. Перечитайте " +
                "приложения сметы.", e);
        if (e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is RateMatch or ResourceMatch))
            return new ConflictException(
                "Запомненное сопоставление тем временем изменили или забыли, и это действие не выполнено. Перечитайте " +
                "список запомненного и повторите.", e);
        if (e is DbUpdateConcurrencyException && e.Entries.Any(x => x.Entity is Offer or OfferLine or OfferSectionMarkup))
            return new ConflictException(
                "КП тем временем изменили или удалили в другой вкладке, и эта правка не записана — целиком, ни одной " +
                "частью. Перечитайте КП и повторите.", e);
        if (e.InnerException is PostgresException { ConstraintName: "ux_offer_versions_number" })
            return new ConflictException("Новую версию КП уже создали в другой вкладке. Перечитайте КП и повторите.", e);
        if (e.InnerException is PostgresException { ConstraintName: OfferNumberKey or OfferFormattedNumberKey })
            return new ConflictException(
                "Одновременно заводилось другое КП, и номер достался ему — это КП не заведено. Повторите: оно получит " +
                "следующий номер.", e);
        if (e is DbUpdateConcurrencyException)
            return new ConflictException(
                "Смету тем временем изменили, и эта правка не записана — целиком, ни одной частью. Перечитайте " +
                "смету и повторите: записанная поверх, правка затёрла бы чужую.", e);

        bool Deleting<T>() where T : class => ChangeTracker.Entries<T>().Any(x => x.State == EntityState.Deleted);

        return (e.InnerException as PostgresException)?.ConstraintName switch
        {
            CurrentRevisionKey when Deleting<EstimateRevision>() => new ConflictException(
                "Редакцию нельзя удалить: она действующая — по ней считается план стройки. Сначала сделайте " +
                "действующей другую редакцию.", e),
            CurrentRevisionKey => new ConflictException(
                "Редакцию тем временем удалили, и действующей она не стала. Перечитайте смету и выберите " +
                "действующую из оставшихся.", e),
            RevisionEstimateKey when Deleting<Estimate>() => new ConflictException(
                "Смету нельзя удалить: у неё есть редакции. Удаляется только смета без редакций.", e),
            RevisionEstimateKey => new ConflictException(
                "Смету тем временем удалили, и редакция в неё не записана. Заведите смету заново и повторите.", e),
            RevisionImportKey => new ConflictException(
                "Из этого импорта редакция уже создана — в другой вкладке или повторным нажатием. Перечитайте отчёт " +
                "импорта: в нём она названа.", e),
            OfferRevisionKey when Deleting<EstimateRevision>() => new ConflictException(
                "Редакцию нельзя удалить: из неё сделано коммерческое предложение — оно читает редакцию такой, какой " +
                "его сделали.", e),
            OfferRevisionKey => new ConflictException(
                "Редакцию тем временем удалили, и КП из неё не заведено. Перечитайте смету и выберите редакцию из " +
                "оставшихся.", e),
            RevisionNumberKey => new ConflictException(
                "В смету одновременно записывалась другая редакция, и эта не записана. Повторите — она получит " +
                "следующий номер.", e),
            _ => null,
        };
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        EstimateModel.Configure(builder);
        EstimateWorkAssignment.Map(builder);
        DistributionModel.Configure(builder);
        AttachmentModel.Configure(builder);
        OfferModel.Configure(builder);
        OfferVersion.Map(builder);
        PriceListEntry.Map(builder);
        CalendarModel.Configure(builder);
        ScheduleModel.Configure(builder);
        ScheduleModel.ConfigureLinks(builder);
        ScheduleWorkHistory.Map(builder);
        PositionFactAllocation.Map(builder);
    }
}
