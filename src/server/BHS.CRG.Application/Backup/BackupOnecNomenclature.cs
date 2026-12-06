namespace BHS.CRG.Application.Backup;

public sealed record BackupOnecNomenclature(Guid? SelectedSourceId, BackupOnecSource[] Sources,
    BackupOnecAttempt[] Attempts, BackupOnecMatch[]? Matches = null);

public sealed record BackupOnecMatch(Guid SourceId, string Kind, Guid RefKey,
    Guid? LocalPositionId, Guid Revision, Guid ChangedBy, DateTimeOffset ChangedAt);

public sealed record BackupOnecSource(Guid Id, string Profile, BackupOnecGeneration? Current);

public sealed record BackupOnecGeneration(Guid Id, DateTimeOffset PublishedAt, BackupOnecNode[] Nodes);

public sealed record BackupOnecNode(string Kind, Guid RefKey, Guid? ParentKey, Guid? UnitKey, Guid? CategoryKey,
    string? Code, string? Description, string? Article, string? DataVersion, bool IsFolder, bool DeletionMark);

public sealed record BackupOnecAttempt(Guid Id, Guid SourceId, Guid SettingsVersion, string Status, DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt, DateTimeOffset FinishedAt, string? ErrorCode,
    int? NomenclatureCount, int? CategoryCount, int? UnitCount);
