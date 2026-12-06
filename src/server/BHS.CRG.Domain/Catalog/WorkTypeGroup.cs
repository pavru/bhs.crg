using BHS.CRG.Domain.Common;

namespace BHS.CRG.Domain.Catalog;

/// <summary>Локальная ветка классификатора видов работ. Идентификаторы карточек в дереве не хранятся.</summary>
public sealed class WorkTypeGroup
{
    public const int NameLimit = 200;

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
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > NameLimit)
            throw new InvalidRequestException($"Название группы должно содержать от 1 до {NameLimit} символов.");
        return trimmed;
    }

    public void RenameAndMove(string name, Guid? parentId)
    {
        var normalized = NormalizeName(name);
        if (Name == normalized && ParentId == parentId) return;
        Name = normalized;
        ParentId = parentId;
        Version = Guid.NewGuid();
    }

    public void Archive()
    {
        if (Archived) return;
        Archived = true;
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
