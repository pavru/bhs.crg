using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BHS.CRG.Infrastructure.Persistence.Configurations;

internal sealed class NomenclatureGroupConfiguration :
    IEntityTypeConfiguration<NomenclatureGroup>,
    IEntityTypeConfiguration<NomenclatureGroupSet>,
    IEntityTypeConfiguration<NomenclatureGroupMembership>
{
    public void Configure(EntityTypeBuilder<NomenclatureGroup> group)
    {
        group.ToTable("nomenclature_groups", table =>
            table.HasCheckConstraint("CK_nomenclature_groups_parent", "\"ParentId\" <> \"Id\""));
        group.HasKey(x => x.Id);
        group.Property(x => x.Name).HasMaxLength(WorkTypeGroup.NameLimit).IsRequired();
        group.HasOne<NomenclatureGroup>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<NomenclatureGroupSet> set)
    {
        set.ToTable("nomenclature_group_sets");
        set.HasKey(x => x.PositionId);
        set.HasOne<DomainObject>().WithMany().HasForeignKey(x => x.PositionId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<NomenclatureGroupMembership> membership)
    {
        membership.ToTable("nomenclature_group_memberships");
        membership.HasKey(x => new { x.PositionId, x.GroupId });
        membership.HasIndex(x => new { x.GroupId, x.PositionId });
        membership.HasOne<DomainObject>().WithMany().HasForeignKey(x => x.PositionId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName(NomenclatureGroupMembership.PositionForeignKey);
        membership.HasOne<NomenclatureGroupSet>().WithMany().HasForeignKey(x => x.PositionId)
            .OnDelete(DeleteBehavior.Restrict);
        membership.HasOne<NomenclatureGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
    }
}
