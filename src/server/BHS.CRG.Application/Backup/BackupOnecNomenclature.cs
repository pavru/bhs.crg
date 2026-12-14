namespace BHS.CRG.Application.Backup;

public sealed record BackupOnecNomenclature(Guid? SelectedSourceId, BackupOnecSource[] Sources,
    BackupOnecAttempt[] Attempts, BackupOnecMatch[]? Matches = null, BackupOnecAttempt[]? DirectionalAttempts = null);

public sealed record BackupOnecMatch(Guid SourceId, string Kind, Guid RefKey,
    Guid? LocalPositionId, Guid Revision, Guid ChangedBy, DateTimeOffset ChangedAt);

public sealed record BackupOnecSource(Guid Id, string Profile, BackupOnecGeneration? Current,
    Guid? WorkTypesGenerationId = null, Guid? ProjectsGenerationId = null, Guid? UnitsGenerationId = null,
    BackupOnecGeneration[]? AdditionalGenerations = null, BackupOnecNode[]? CurrentAdditionalNodes = null);

public sealed record BackupOnecGeneration(Guid Id, DateTimeOffset PublishedAt, BackupOnecNode[] Nodes,
    string Kind = "Legacy", int PublishedScope = 1);

public sealed record BackupOnecNode(string Kind, Guid RefKey, Guid? ParentKey, Guid? UnitKey, Guid? CategoryKey,
    string? Code, string? Description, string? Article, string? DataVersion, bool IsFolder, bool DeletionMark,
    string? ItemType = null, string? FullDescription = null, string? InternationalAbbreviation = null,
    int VisibleIn = 0);

public sealed record BackupOnecAttempt(Guid Id, Guid SourceId, Guid SettingsVersion, string Status, DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt, DateTimeOffset FinishedAt, string? ErrorCode,
    int? NomenclatureCount, int? CategoryCount, int? UnitCount, int? ProjectCount = null, int Scope = 1,
    string? NomenclatureError = null, string? ProjectsError = null, string? UnitsError = null,
    int? UnknownTypeCount = null, int RevokedScope = 0);
