using System.Text.Json;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan.Schedules;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.PositionProgress;

internal sealed record FactPart(Guid RevisionId, Guid RowId, Guid AssignmentId, decimal Volume);

internal sealed class PositionFactAllocation
{
    private PositionFactAllocation() { }

    public Guid ConstructionId { get; private init; }
    public string Key { get; private init; } = null!;
    public Guid PlanItemId { get; private set; }
    public Guid? SectionId { get; private set; }
    public Guid? ScheduleWorkId { get; private set; }
    public DateOnly Date { get; private set; }
    public string Shift { get; private set; } = null!;
    public string Fingerprint { get; private set; } = null!;
    public string PartsJson { get; private set; } = "[]";
    public Guid? ChangedBy { get; private set; }
    public DateTimeOffset ChangedAt { get; private set; }
    public Guid Version { get; private set; }

    internal static PositionFactAllocation Create(Guid site, string key) => new() { ConstructionId = site, Key = key };

    internal FactPart[] Parts() => JsonSerializer.Deserialize<FactPart[]>(PartsJson) ?? [];

    internal void Replace(EstimateActualWork fact, string fingerprint,
        IReadOnlyList<FactPart> parts, Guid? actor, DateTimeOffset now)
    {
        PlanItemId = fact.Work.PlanItemId;
        SectionId = fact.Work.SectionId;
        ScheduleWorkId = fact.ScheduleWorkId;
        Date = fact.Work.Date;
        Shift = fact.Work.Shift;
        Fingerprint = fingerprint;
        PartsJson = JsonSerializer.Serialize(parts);
        ChangedBy = actor;
        ChangedAt = now;
        Version = Guid.NewGuid();
    }

    internal static string KeyOf(EstimateActualWork fact) => ScheduleSource.Hash(FormattableString.Invariant(
        $"{fact.Work.PlanItemId:N}:{fact.Work.SectionId:N}:{fact.Work.Date:yyyy-MM-dd}:{fact.Work.Shift}:{fact.ScheduleWorkId:N}"));

    internal static void Map(ModelBuilder builder)
    {
        var row = builder.Entity<PositionFactAllocation>();
        row.ToTable("position_fact_allocations");
        row.HasKey(x => new { x.ConstructionId, x.Key });
        row.Property(x => x.ConstructionId).HasColumnName("construction_id");
        row.Property(x => x.Key).HasColumnName("fact_key").HasMaxLength(64);
        row.Property(x => x.PlanItemId).HasColumnName("plan_item_id");
        row.Property(x => x.SectionId).HasColumnName("section_id");
        row.Property(x => x.ScheduleWorkId).HasColumnName("schedule_work_id");
        row.Property(x => x.Date).HasColumnName("date");
        row.Property(x => x.Shift).HasColumnName("shift").HasMaxLength(8);
        row.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
        row.Property(x => x.PartsJson).HasColumnName("parts").HasColumnType("jsonb");
        row.Property(x => x.ChangedBy).HasColumnName("changed_by");
        row.Property(x => x.ChangedAt).HasColumnName("changed_at");
        row.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
    }
}
