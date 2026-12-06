using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Onec;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BHS.CRG.Infrastructure.Persistence.Configurations;

internal sealed class OnecMatchConfiguration : IEntityTypeConfiguration<OnecMatch>
{
    public void Configure(EntityTypeBuilder<OnecMatch> b)
    {
        b.ToTable("onec_nomenclature_matches", table => table.HasCheckConstraint(
            "ck_onec_nomenclature_matches_kind", "kind = 'Nomenclature'"));
        b.HasKey(row => new { row.SourceId, row.Kind, row.RefKey });
        b.Property(row => row.SourceId).HasColumnName("source_id");
        b.Property(row => row.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(16);
        b.Property(row => row.RefKey).HasColumnName("ref_key");
        b.Property(row => row.LocalPositionId).HasColumnName("local_position_id");
        b.Property(row => row.Revision).HasColumnName("revision");
        b.Property(row => row.ChangedBy).HasColumnName("changed_by");
        b.Property(row => row.ChangedAt).HasColumnName("changed_at");
        b.HasOne<OnecSource>().WithMany().HasForeignKey(row => row.SourceId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DomainObject>().WithMany().HasForeignKey(row => row.LocalPositionId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName(OnecMatch.TargetForeignKey);
    }
}
