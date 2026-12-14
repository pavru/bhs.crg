using BHS.CRG.Infrastructure.Onec;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BHS.CRG.Infrastructure.Persistence.Configurations;

internal sealed class OnecNomenclatureConfiguration :
    IEntityTypeConfiguration<OnecSetting>, IEntityTypeConfiguration<OnecSource>,
    IEntityTypeConfiguration<OnecAttempt>, IEntityTypeConfiguration<OnecGeneration>,
    IEntityTypeConfiguration<OnecNode>
{
    public void Configure(EntityTypeBuilder<OnecSetting> b)
    {
        b.ToTable("onec_nomenclature_settings", table =>
        {
            table.HasCheckConstraint("ck_onec_setting_slot", "id = 1");
            table.HasCheckConstraint("ck_onec_setting_active",
                "NOT enabled OR (source_id IS NOT NULL AND profile IS NOT NULL AND fingerprint IS NOT NULL)");
        });
        b.HasKey(row => row.Id);
        b.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(row => row.SourceId).HasColumnName("source_id");
        b.Property(row => row.Profile).HasColumnName("profile").HasMaxLength(32);
        b.Property(row => row.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
        b.Property(row => row.Version).HasColumnName("version").IsConcurrencyToken();
        b.Property(row => row.Enabled).HasColumnName("enabled");
        b.Property(row => row.Managed).HasColumnName("managed");
        b.Property(row => row.BaseUrl).HasColumnName("base_url");
        b.Property(row => row.Username).HasColumnName("username");
        b.Property(row => row.ProtectedPassword).HasColumnName("protected_password");
        b.Property(row => row.AllowLocalHttp).HasColumnName("allow_local_http");
        b.HasData(new OnecSetting { Version = OnecSetting.InitialVersion });
    }

    public void Configure(EntityTypeBuilder<OnecSource> b)
    {
        b.ToTable("onec_nomenclature_sources");
        b.HasKey(row => row.Id);
        b.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(row => row.Profile).HasColumnName("profile").HasMaxLength(32);
        b.Property(row => row.CurrentGenerationId).HasColumnName("current_generation_id");
        b.Property(row => row.WorkTypesGenerationId).HasColumnName("work_types_generation_id");
        b.Property(row => row.ProjectsGenerationId).HasColumnName("projects_generation_id");
        b.Property(row => row.UnitsGenerationId).HasColumnName("units_generation_id");
    }

    public void Configure(EntityTypeBuilder<OnecAttempt> b)
    {
        b.ToTable("onec_nomenclature_attempts");
        b.HasKey(row => row.Id);
        b.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(row => row.JobId).HasColumnName("job_id");
        b.Property(row => row.SourceId).HasColumnName("source_id");
        b.Property(row => row.SettingsVersion).HasColumnName("settings_version");
        b.Property(row => row.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16);
        b.Property(row => row.CreatedAt).HasColumnName("created_at");
        b.Property(row => row.StartedAt).HasColumnName("started_at");
        b.Property(row => row.FinishedAt).HasColumnName("finished_at");
        b.Property(row => row.ErrorCode).HasColumnName("error_code").HasMaxLength(64);
        b.Property(row => row.NomenclatureCount).HasColumnName("nomenclature_count");
        b.Property(row => row.CategoryCount).HasColumnName("category_count");
        b.Property(row => row.UnitCount).HasColumnName("unit_count");
        b.Property(row => row.ProjectCount).HasColumnName("project_count");
        b.Property(row => row.Scope).HasColumnName("scope").HasDefaultValue(OnecSnapshotScope.Stock);
        b.Property(row => row.RevokedScope).HasColumnName("revoked_scope");
        b.Property(row => row.NomenclatureError).HasColumnName("nomenclature_error").HasMaxLength(64);
        b.Property(row => row.ProjectsError).HasColumnName("projects_error").HasMaxLength(64);
        b.Property(row => row.UnitsError).HasColumnName("units_error").HasMaxLength(64);
        b.Property(row => row.UnknownTypeCount).HasColumnName("unknown_type_count");
        b.HasOne<OnecSource>().WithMany().HasForeignKey(row => row.SourceId);
        b.HasIndex(row => row.JobId).IsUnique();
        b.HasIndex(row => new { row.SourceId, row.CreatedAt, row.Id });
    }

    public void Configure(EntityTypeBuilder<OnecGeneration> b)
    {
        b.ToTable("onec_nomenclature_generations");
        b.HasKey(row => row.Id);
        b.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(row => row.SourceId).HasColumnName("source_id");
        b.Property(row => row.PublishedAt).HasColumnName("published_at");
        b.Property(row => row.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(16)
            .HasDefaultValue(OnecSnapshotKind.Legacy);
        b.Property(row => row.PublishedScope).HasColumnName("published_scope").HasDefaultValue(OnecSnapshotScope.Stock);
        b.HasOne<OnecSource>().WithMany().HasForeignKey(row => row.SourceId);
    }

    public void Configure(EntityTypeBuilder<OnecNode> b)
    {
        b.ToTable("onec_nomenclature_nodes");
        b.HasKey(row => new { row.GenerationId, row.Kind, row.RefKey });
        b.Property(row => row.GenerationId).HasColumnName("generation_id");
        b.Property(row => row.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(16);
        b.Property(row => row.RefKey).HasColumnName("ref_key");
        b.Property(row => row.ParentKey).HasColumnName("parent_key");
        b.Property(row => row.UnitKey).HasColumnName("unit_key");
        b.Property(row => row.CategoryKey).HasColumnName("category_key");
        b.Property(row => row.Code).HasColumnName("code");
        b.Property(row => row.Description).HasColumnName("description");
        b.Property(row => row.Article).HasColumnName("article");
        b.Property(row => row.DataVersion).HasColumnName("data_version");
        b.Property(row => row.IsFolder).HasColumnName("is_folder");
        b.Property(row => row.DeletionMark).HasColumnName("deletion_mark");
        b.Property(row => row.ItemType).HasColumnName("item_type");
        b.Property(row => row.FullDescription).HasColumnName("full_description");
        b.Property(row => row.InternationalAbbreviation).HasColumnName("international_abbreviation");
        b.Property(row => row.VisibleIn).HasColumnName("visible_in");
        b.HasOne<OnecGeneration>().WithMany().HasForeignKey(row => row.GenerationId);
    }
}
