using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BHS.CRG.Infrastructure.Persistence.Configurations;

internal sealed class WorkTypeGroupConfiguration :
    IEntityTypeConfiguration<WorkTypeGroup>,
    IEntityTypeConfiguration<WorkTypeGroupSet>,
    IEntityTypeConfiguration<WorkTypeGroupMembership>
{
    public void Configure(EntityTypeBuilder<WorkTypeGroup> group)
    {
        group.ToTable("work_type_groups", table =>
            table.HasCheckConstraint("CK_work_type_groups_parent", "\"ParentId\" <> \"Id\""));
        group.HasKey(x => x.Id);
        group.Property(x => x.Name).HasMaxLength(WorkTypeGroup.NameLimit).IsRequired();
        group.HasOne<WorkTypeGroup>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<WorkTypeGroupSet> set)
    {
        set.ToTable("work_type_group_sets");
        set.HasKey(x => x.WorkTypeId);
        set.HasOne<DomainObject>().WithMany().HasForeignKey(x => x.WorkTypeId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<WorkTypeGroupMembership> membership)
    {
        membership.ToTable("work_type_group_memberships");
        membership.HasKey(x => new { x.WorkTypeId, x.GroupId });
        membership.HasOne<WorkTypeGroupSet>().WithMany().HasForeignKey(x => x.WorkTypeId).OnDelete(DeleteBehavior.Cascade);
        membership.HasOne<WorkTypeGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
    }
}
