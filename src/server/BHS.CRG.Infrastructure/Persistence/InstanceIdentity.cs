using BHS.CRG.Application.Activity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BHS.CRG.Infrastructure.Persistence;

internal sealed class InstanceIdentity
{
    public int Id { get; private set; }
    public Guid InstanceId { get; set; }
    public long Version { get; set; }
}

internal sealed class InstanceIdentityConfiguration : IEntityTypeConfiguration<InstanceIdentity>
{
    public void Configure(EntityTypeBuilder<InstanceIdentity> entity)
    {
        entity.ToTable("instance_identity", "public", table =>
            table.HasCheckConstraint("CK_instance_identity_singleton", """
                "Id" = 1 AND "InstanceId" <> '00000000-0000-0000-0000-000000000000' AND "Version" > 0
                """));
        entity.HasKey(identity => identity.Id);
        entity.Property(identity => identity.Id).ValueGeneratedNever();
        entity.Property(identity => identity.Version).IsConcurrencyToken();
    }
}

public sealed record InstanceIdentityState(Guid InstanceId, long Version);

public sealed class InstanceIdentityStore(AppDbContext db, IActivityLog activity)
{
    public Task<InstanceIdentityState> ReadAsync(CancellationToken ct) =>
        db.Set<InstanceIdentity>().AsNoTracking()
            .Select(identity => new InstanceIdentityState(identity.InstanceId, identity.Version))
            .SingleAsync(ct);

    public Task InitializeAsync(CancellationToken ct = default) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO public.instance_identity ("Id", "InstanceId", "Version")
            VALUES (1, {Guid.NewGuid()}, 1)
            ON CONFLICT ("Id") DO NOTHING
            """, ct);

    public async Task<InstanceIdentityState> ForkAsync(long version, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var current = await LockAsync(version, ct);
        var result = await ChangeAsync(current, Guid.NewGuid(), ActivityActions.InstanceForked, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    internal async Task<InstanceIdentityState> LockAsync(long version, CancellationToken ct)
    {
        var rows = await db.Set<InstanceIdentity>().FromSqlRaw("""
            SELECT * FROM public.instance_identity WHERE "Id" = 1 FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        var current = rows.Single();
        if (current.Version != version)
            throw new ConflictException("Идентичность экземпляра уже изменилась. Прочитайте её актуальную версию.");
        return new(current.InstanceId, current.Version);
    }

    internal async Task<InstanceIdentityState> ChangeAsync(
        InstanceIdentityState current, Guid next, ActivityAction action, CancellationToken ct)
    {
        if (current.InstanceId == next) return current;
        var version = current.Version + 1;
        var updated = await db.Set<InstanceIdentity>().Where(row => row.Id == 1 && row.Version == current.Version)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.InstanceId, next)
                .SetProperty(row => row.Version, version), ct);
        if (updated != 1)
            throw new ConflictException("Идентичность экземпляра уже изменилась. Прочитайте её актуальную версию.");
        await activity.RecordAsync(action, targetLabel: "Идентичность экземпляра",
            before: current.InstanceId.ToString(), after: next.ToString(), ct: ct);
        return new(next, version);
    }
}
