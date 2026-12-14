namespace BHS.CRG.Infrastructure.Onec;

public sealed class OnecSetting
{
    public const int Slot = 1;
    internal static readonly Guid InitialVersion = new("9a402bd3-8839-4599-94bc-261d4f383960");

    public int Id { get; set; } = Slot;
    public Guid? SourceId { get; set; }
    public string? Profile { get; set; }
    public string? Fingerprint { get; set; }
    public Guid Version { get; set; }
    public bool Enabled { get; set; }
    public bool Managed { get; set; }
    public string? BaseUrl { get; set; }
    public string? Username { get; set; }
    public string? ProtectedPassword { get; set; }
    public bool AllowLocalHttp { get; set; }
}

public sealed class OnecSource
{
    public Guid Id { get; set; }
    public required string Profile { get; set; }
    public Guid? CurrentGenerationId { get; set; }
    public Guid? WorkTypesGenerationId { get; set; }
    public Guid? ProjectsGenerationId { get; set; }
    public Guid? UnitsGenerationId { get; set; }
}

[Flags]
public enum OnecSnapshotScope
{
    None = 0, Stock = 1, WorkTypes = 2, Projects = 4, Units = 8
}

public enum OnecSnapshotKind
{
    Legacy, Nomenclature, Projects, Units
}

public enum OnecAttemptStatus
{
    Queued, Running, Succeeded, Failed, Interrupted, Cancelled
}

public enum OnecEntityKind
{
    Nomenclature, Category, Unit, Project
}

public sealed class OnecAttempt
{
    public Guid Id { get; set; }
    public Guid? JobId { get; set; }
    public Guid SourceId { get; set; }
    public Guid SettingsVersion { get; set; }
    public OnecAttemptStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? ErrorCode { get; set; }
    public int? NomenclatureCount { get; set; }
    public int? CategoryCount { get; set; }
    public int? UnitCount { get; set; }
    public int? ProjectCount { get; set; }
    public OnecSnapshotScope Scope { get; set; } = OnecSnapshotScope.Stock;
    public OnecSnapshotScope RevokedScope { get; set; }
    public string? NomenclatureError { get; set; }
    public string? ProjectsError { get; set; }
    public string? UnitsError { get; set; }
    public int? UnknownTypeCount { get; set; }
}

public sealed class OnecGeneration
{
    public Guid Id { get; set; }
    public Guid SourceId { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
    public OnecSnapshotKind Kind { get; set; }
    public OnecSnapshotScope PublishedScope { get; set; } = OnecSnapshotScope.Stock;
}

public sealed class OnecNode
{
    public Guid GenerationId { get; set; }
    public OnecEntityKind Kind { get; set; }
    public Guid RefKey { get; set; }
    public Guid? ParentKey { get; set; }
    public Guid? UnitKey { get; set; }
    public Guid? CategoryKey { get; set; }
    public string? Code { get; set; }
    public string? Description { get; set; }
    public string? Article { get; set; }
    public string? DataVersion { get; set; }
    public bool IsFolder { get; set; }
    public bool DeletionMark { get; set; }
    public string? ItemType { get; set; }
    public string? FullDescription { get; set; }
    public string? InternationalAbbreviation { get; set; }
    public OnecSnapshotScope VisibleIn { get; set; }
}
