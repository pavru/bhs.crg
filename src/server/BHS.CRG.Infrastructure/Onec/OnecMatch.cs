namespace BHS.CRG.Infrastructure.Onec;

public sealed class OnecMatch
{
    public const string PrimaryKey = "PK_onec_nomenclature_matches";
    public const string TargetForeignKey = "fk_onec_nomenclature_matches_target";
    public Guid SourceId { get; init; }
    public OnecEntityKind Kind { get; init; } = OnecEntityKind.Nomenclature;
    public Guid RefKey { get; init; }
    public Guid? LocalPositionId { get; set; }
    public Guid Revision { get; set; }
    public Guid ChangedBy { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}
