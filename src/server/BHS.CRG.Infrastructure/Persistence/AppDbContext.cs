using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Templates;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Onec;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

// Identity (AspNetUsers/Roles) и доменные агрегаты намеренно в одном DbContext / одной истории
// миграций. Разделять только при появлении конкретной причины: раздельное масштабирование,
// независимое версионирование Identity или явная мультитенантность — сейчас (один Postgres, один
// API-контейнер) разделение добавило бы сложность (два набора миграций, транзакции через границу)
// без требования. См. память project_data_access_convention.
public class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<CatalogEntity> CatalogEntities => Set<CatalogEntity>();
    public DbSet<BHS.CRG.Domain.Objects.DomainObject> DomainObjects => Set<BHS.CRG.Domain.Objects.DomainObject>();
    public DbSet<BHS.CRG.Domain.Catalog.WorkTypeGroupSet> WorkTypeGroupSets => Set<BHS.CRG.Domain.Catalog.WorkTypeGroupSet>();
    public DbSet<BHS.CRG.Domain.Catalog.WorkTypeGroupMembership> WorkTypeGroupMemberships => Set<BHS.CRG.Domain.Catalog.WorkTypeGroupMembership>();
    public DbSet<BHS.CRG.Domain.Catalog.NomenclatureGroupSet> NomenclatureGroupSets => Set<BHS.CRG.Domain.Catalog.NomenclatureGroupSet>();
    public DbSet<BHS.CRG.Domain.Catalog.NomenclatureGroupMembership> NomenclatureGroupMemberships => Set<BHS.CRG.Domain.Catalog.NomenclatureGroupMembership>();
    public DbSet<BHS.CRG.Domain.Objects.DocumentFacet> DocumentFacets => Set<BHS.CRG.Domain.Objects.DocumentFacet>();
    public DbSet<PrimitiveType> PrimitiveTypes => Set<PrimitiveType>();
    public DbSet<EnumType> EnumTypes => Set<EnumType>();
    public DbSet<DocumentType> DocumentTypes => Set<DocumentType>();
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<TemplateAsset> TemplateAssets => Set<TemplateAsset>();
    public DbSet<BHS.CRG.Domain.Recognition.RecognitionProfile> RecognitionProfiles => Set<BHS.CRG.Domain.Recognition.RecognitionProfile>();
    public DbSet<Construction> Constructions => Set<Construction>();
    public DbSet<Section> Sections => Set<Section>();
    public DbSet<DocumentSet> DocumentSets => Set<DocumentSet>();

    /// <summary>Перечень работ стройки (ТЗ CORE-10, issue #964): позиция-якорь всех модулей.</summary>
    public DbSet<WorkPlanItem> WorkPlanItems => Set<WorkPlanItem>();
    public DbSet<DocumentSetPlanItem> DocumentSetPlans => Set<DocumentSetPlanItem>();
    public DbSet<GeneratedFile> GeneratedFiles => Set<GeneratedFile>();
    public DbSet<DocumentSetOutput> DocumentSetOutputs => Set<DocumentSetOutput>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<TypstUserLib> TypstUserLibs => Set<TypstUserLib>();
    public DbSet<TypstUserLibFile> TypstUserLibFiles => Set<TypstUserLibFile>();
    public DbSet<DataSetFile> DataSetFiles => Set<DataSetFile>();
    public DbSet<DataSetSource> DataSetSources => Set<DataSetSource>();
    public DbSet<DataSetBinding> DataSetBindings => Set<DataSetBinding>();
    public DbSet<DataSetBindingTemplate> DataSetBindingTemplates => Set<DataSetBindingTemplate>();
    public DbSet<DataSetProcessingTemplate> DataSetProcessingTemplates => Set<DataSetProcessingTemplate>();
    public DbSet<QualityDocument> QualityDocuments => Set<QualityDocument>();
    public DbSet<MaterialQualityLink> MaterialQualityLinks => Set<MaterialQualityLink>();
    public DbSet<QualityAuditRun> QualityAuditRuns => Set<QualityAuditRun>();
    public DbSet<BHS.CRG.Domain.Settings.IntegrationSettingsEntity> IntegrationSettings => Set<BHS.CRG.Domain.Settings.IntegrationSettingsEntity>();
    public DbSet<BHS.CRG.Domain.Settings.ServiceStateEntity> ServiceState => Set<BHS.CRG.Domain.Settings.ServiceStateEntity>();

    /// <summary>Предпочтения пользователя на сервере (ТЗ CORE-25.3): тема, язык и что придёт дальше.</summary>
    public DbSet<BHS.CRG.Domain.Settings.UserSetting> UserSettings => Set<BHS.CRG.Domain.Settings.UserSetting>();

    /// <summary>Недавно открытые записи пользователя (ТЗ CORE-25.3, «Недавние» Главной, shell-08).</summary>
    public DbSet<BHS.CRG.Domain.Settings.UserRecentRecord> UserRecentRecords => Set<BHS.CRG.Domain.Settings.UserRecentRecord>();

    /// <summary>Сохранённые представления таблиц (ТЗ CORE-33, issue #1095): личные и общие.</summary>
    public DbSet<BHS.CRG.Domain.Tables.SavedTableView> SavedTableViews => Set<BHS.CRG.Domain.Tables.SavedTableView>();

    /// <summary>Связь «учётная запись → сотрудник» (ТЗ WORK-47, CORE-7): строго один к одному.</summary>
    public DbSet<BHS.CRG.Domain.Catalog.EmployeeAccount> EmployeeAccounts => Set<BHS.CRG.Domain.Catalog.EmployeeAccount>();

    /// <summary>Настройки экземпляра системы (ТЗ CORE-25.3, issue #960): часовой пояс компании.</summary>
    public DbSet<BHS.CRG.Domain.Settings.AppSetting> AppSettings => Set<BHS.CRG.Domain.Settings.AppSetting>();
    public DbSet<BHS.CRG.Domain.Notifications.Notification> Notifications => Set<BHS.CRG.Domain.Notifications.Notification>();
    public DbSet<BHS.CRG.Domain.Notifications.NotificationUserState> NotificationUserStates
        => Set<BHS.CRG.Domain.Notifications.NotificationUserState>();
    public DbSet<BHS.CRG.Domain.Jobs.Job> Jobs => Set<BHS.CRG.Domain.Jobs.Job>();
    public DbSet<OnecSetting> OnecSettings => Set<OnecSetting>();
    public DbSet<OnecSource> OnecSources => Set<OnecSource>();
    public DbSet<OnecAttempt> OnecAttempts => Set<OnecAttempt>();
    public DbSet<OnecGeneration> OnecGenerations => Set<OnecGeneration>();
    public DbSet<OnecNode> OnecNodes => Set<OnecNode>();
    public DbSet<OnecMatch> OnecMatches => Set<OnecMatch>();
    public DbSet<BHS.CRG.Domain.Reconciliation.ReconciliationDefinition> Reconciliations
        => Set<BHS.CRG.Domain.Reconciliation.ReconciliationDefinition>();
    public DbSet<BHS.CRG.Domain.Reconciliation.ReconciliationRun> ReconciliationRuns
        => Set<BHS.CRG.Domain.Reconciliation.ReconciliationRun>();
    public DbSet<BHS.CRG.Domain.Reconciliation.ReconciliationFinding> ReconciliationFindings
        => Set<BHS.CRG.Domain.Reconciliation.ReconciliationFinding>();
    public DbSet<BHS.CRG.Domain.Reconciliation.ReconciliationDecision> ReconciliationDecisions
        => Set<BHS.CRG.Domain.Reconciliation.ReconciliationDecision>();
    public DbSet<BHS.CRG.Domain.Reconciliation.AgentObservation> AgentObservations
        => Set<BHS.CRG.Domain.Reconciliation.AgentObservation>();
    public DbSet<BHS.CRG.Domain.Reconciliation.ReconciliationAlias> ReconciliationAliases
        => Set<BHS.CRG.Domain.Reconciliation.ReconciliationAlias>();
    public DbSet<BHS.CRG.Domain.Support.BugReport> BugReports
        => Set<BHS.CRG.Domain.Support.BugReport>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    /// <summary>Права, объявленные кодом (AUTH-1): наполняется при старте, правится только кодом.</summary>
    public DbSet<BHS.CRG.Domain.Auth.Permission> Permissions
        => Set<BHS.CRG.Domain.Auth.Permission>();
    public DbSet<BHS.CRG.Domain.Storage.BlobRegistryEntry> BlobRegistry
        => Set<BHS.CRG.Domain.Storage.BlobRegistryEntry>();

    /// <summary>Читаемые образы файлов по пути оригинала (issue #1269).</summary>
    public DbSet<BHS.CRG.Domain.Storage.RenditionRecord> Renditions
        => Set<BHS.CRG.Domain.Storage.RenditionRecord>();

    /// <summary>Профили печати читаемого образа книги (issue #1454).</summary>
    public DbSet<BHS.CRG.Domain.Storage.RenditionLayoutProfile> RenditionLayoutProfiles
        => Set<BHS.CRG.Domain.Storage.RenditionLayoutProfile>();

    /// <summary>
    /// Журнал действий (ТЗ CORE-28). Обращаться к набору напрямую позволено ОДНОЙ службе —
    /// <c>Infrastructure/Activity/ActivityLog.cs</c>; сторож <c>ActivityLogInventoryTests</c>
    /// перечисляет упоминания и падает на новом.
    /// </summary>
    public DbSet<BHS.CRG.Domain.Activity.ActivityRecord> ActivityRecords
        => Set<BHS.CRG.Domain.Activity.ActivityRecord>();

    /// <summary>
    /// Закрытия учётного периода (ТЗ CORE-35). Обращаться к набору напрямую позволено ОДНОЙ службе —
    /// <c>Infrastructure/Periods/PeriodClosureService.cs</c>; сторож
    /// <c>PeriodClosureInventoryTests</c> перечисляет упоминания и падает на новом.
    /// </summary>
    public DbSet<BHS.CRG.Domain.Periods.PeriodClosure> PeriodClosures
        => Set<BHS.CRG.Domain.Periods.PeriodClosure>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Триграммы — под поиск «на выбор» по подстроке (issue #1247), см. DomainObjectConfiguration.
        // Расширение ставит миграция, а не установщик: так оно приходит и обновлению у заказчика, и
        // каждой тестовой базе. Роль приложения — владелец базы, а модуль «trusted»: прав хватает.
        builder.HasPostgresExtension("pg_trgm");
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RefuseAppendOnlyEdits();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        RefuseAppendOnlyEdits();
        try
        {
            return ChangeTracker.Entries().Any(entry =>
                entry.State == EntityState.Deleted && entry.Entity is MaterialQualityLink or QualityDocument)
                ? await SaveWithMaterialLinkCleanupAsync(acceptAllChangesOnSuccess, ct)
                : await base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
            { SqlState: Npgsql.PostgresErrorCodes.ForeignKeyViolation, ConstraintName: OnecMatch.TargetForeignKey }
            && ChangeTracker.Entries<DomainObject>().Any(entry => entry.State == EntityState.Deleted))
        {
            throw new BHS.CRG.Domain.Common.ConflictException(
                "Нельзя удалить запись — на неё ссылаются сопоставления номенклатуры 1С.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
            { SqlState: Npgsql.PostgresErrorCodes.ForeignKeyViolation or Npgsql.PostgresErrorCodes.RestrictViolation,
              ConstraintName: BHS.CRG.Domain.Catalog.NomenclatureGroupMembership.PositionForeignKey
                or BHS.CRG.Domain.Catalog.NomenclatureGroupMembership.SetForeignKey }
            && ChangeTracker.Entries<DomainObject>().Any(entry => entry.State == EntityState.Deleted))
        {
            throw new BHS.CRG.Domain.Common.ConflictException(BHS.CRG.Domain.Catalog.NomenclatureGroupMembership.DeletionConflict);
        }
    }

    private async Task<int> SaveWithMaterialLinkCleanupAsync(bool acceptAllChangesOnSuccess, CancellationToken ct)
    {
        const string savepoint = "material_link_cleanup";
        var outer = Database.CurrentTransaction;
        await using var transaction = outer is null ? await Database.BeginTransactionAsync(ct) : null;
        if (outer is not null) await outer.CreateSavepointAsync(savepoint, ct);
        int saved;
        try
        {
            saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            // FK мог удалить связи из других областей. Убираем снимки по результату каскада:
            // связь, которую успели перепривязать к другому сертификату, останется.
            await MaterialLinkHistory.RemoveOrphansAsync(this, ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            if (outer is not null) await outer.ReleaseSavepointAsync(savepoint, ct);
        }
        catch
        {
            if (outer is not null) await outer.RollbackToSavepointAsync(savepoint, CancellationToken.None);
            throw;
        }

        if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
        return saved;
    }

    /// <summary>
    /// Дописываемые записи ядра (<see cref="BHS.CRG.Domain.Common.IAppendOnlyRecord" />) — журнал
    /// действий (ТЗ CORE-28) и закрытия периода (ТЗ CORE-35): правка и удаление отвергаются здесь, в
    /// единственной точке сохранения.
    ///
    /// По пометке на сущности, а не по имени типа: защита, знавшая один журнал, оставила бы вторую
    /// дописываемую таблицу без себя молча (issue #1081).
    ///
    /// Приватных сеттеров для этого мало: <c>ChangeTracker</c> ставит состояние <c>Modified</c> и по
    /// прямому <c>Entry(...).State</c>, и по правке через рефлексию, и запись ушла бы в базу без
    /// единого признака. Отказ громкий и без обработки — поправить журнал может только код, а код
    /// чинят, а не уговаривают.
    ///
    /// ⚠️ Чего это НЕ закрывает: <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> и голый SQL идут мимо
    /// трекера. Их закрывает сторож по исходникам — там, где такую строку ещё можно не дописать.
    /// </summary>
    private void RefuseAppendOnlyEdits()
    {
        var touched = ChangeTracker.Entries<BHS.CRG.Domain.Common.IAppendOnlyRecord>()
            .Where(e => e.State is EntityState.Modified or EntityState.Deleted)
            .Select(e => $"{e.Entity.AppendOnlyLabel} ({e.State})")
            .ToList();

        if (touched.Count == 0) return;

        throw new InvalidOperationException(
            "Дописываемые записи изменению и удалению не подлежат (ТЗ CORE-28, CORE-35), а изменены: " +
            string.Join("; ", touched) +
            ". Новое событие записывается новой строкой: журнал — через IActivityLog.RecordAsync, " +
            "закрытие периода и его отмена — через IPeriodClosures.");
    }
}
