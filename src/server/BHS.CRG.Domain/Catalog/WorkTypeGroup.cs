using BHS.CRG.Domain.Common;

namespace BHS.CRG.Domain.Catalog;

/// <summary>Локальная ветка классификатора видов работ. Идентификаторы карточек в дереве не хранятся.</summary>
public sealed class WorkTypeGroup
{
    public const int NameLimit = 200;
    public static string InvalidName => $"Название группы должно содержать от 1 до {NameLimit} символов.";

    private WorkTypeGroup() { }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public Guid? ParentId { get; private set; }
    public bool Archived { get; private set; }
    public Guid Version { get; private set; }

    public static WorkTypeGroup Create(string name, Guid? parentId) =>
        Restore(Guid.NewGuid(), name, parentId, archived: false);

    public static WorkTypeGroup Restore(Guid id, string name, Guid? parentId, bool archived) =>
        new() { Id = id, Name = NormalizeName(name), ParentId = parentId, Archived = archived, Version = Guid.NewGuid() };

    public static string NormalizeName(string? name)
        => NormalizedNameOrNull(name) ?? throw new InvalidRequestException(InvalidName);

    public static string? NormalizedNameOrNull(string? name)
    {
        var trimmed = name?.Trim();
        return trimmed is { Length: > 0 and <= NameLimit } ? trimmed : null;
    }

    public void RenameAndMove(string name, Guid? parentId)
        => Apply(name, parentId, Archived);

    public void RestoreState(string name, Guid? parentId, bool archived)
        => Apply(name, parentId, archived);

    public void Archive() => Apply(Name, ParentId, archived: true);

    private void Apply(string name, Guid? parentId, bool archived)
    {
        var normalized = NormalizeName(name);
        if (Name == normalized && ParentId == parentId && Archived == archived) return;
        Name = normalized;
        ParentId = parentId;
        Archived = archived;
        Version = Guid.NewGuid();
    }
}

/// <summary>Отдельная версия набора назначений. Запись сохраняется даже после снятия последней группы.</summary>
public sealed class WorkTypeGroupSet
{
    private WorkTypeGroupSet() { }

    public Guid WorkTypeId { get; private set; }
    public Guid Version { get; private set; }

    public static WorkTypeGroupSet Create(Guid workTypeId) =>
        new() { WorkTypeId = workTypeId, Version = Guid.NewGuid() };

    public void Advance() => Version = Guid.NewGuid();
}

/// <summary>Явное назначение группы одному виду работы, независимо от его других назначений.</summary>
public sealed class WorkTypeGroupMembership
{
    private WorkTypeGroupMembership() { }

    public Guid WorkTypeId { get; private set; }
    public Guid GroupId { get; private set; }

    public static WorkTypeGroupMembership Create(Guid workTypeId, Guid groupId) =>
        new() { WorkTypeId = workTypeId, GroupId = groupId };
}
