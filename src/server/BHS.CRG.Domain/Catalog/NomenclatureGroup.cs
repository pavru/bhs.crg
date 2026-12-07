namespace BHS.CRG.Domain.Catalog;

public sealed class NomenclatureGroup
{
    private NomenclatureGroup() { }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public Guid? ParentId { get; private set; }
    public bool Archived { get; private set; }
    public Guid Version { get; private set; }

    public static NomenclatureGroup Create(string name, Guid? parentId) =>
        Restore(Guid.NewGuid(), name, parentId, false);

    public static NomenclatureGroup Restore(Guid id, string name, Guid? parentId, bool archived) =>
        new() { Id = id, Name = WorkTypeGroup.NormalizeName(name), ParentId = parentId,
            Archived = archived, Version = Guid.NewGuid() };

    public void RestoreState(string name, Guid? parentId, bool archived)
    {
        var normalized = WorkTypeGroup.NormalizeName(name);
        if (Name == normalized && ParentId == parentId && Archived == archived) return;
        Name = normalized;
        ParentId = parentId;
        Archived = archived;
        Version = Guid.NewGuid();
    }

    public void Archive() => RestoreState(Name, ParentId, true);
}

public sealed class NomenclatureGroupSet
{
    private NomenclatureGroupSet() { }

    public Guid PositionId { get; private set; }
    public Guid Version { get; private set; }

    public static NomenclatureGroupSet Create(Guid positionId) =>
        new() { PositionId = positionId, Version = Guid.NewGuid() };

    public void Advance() => Version = Guid.NewGuid();
}

public sealed class NomenclatureGroupMembership
{
    public const string PositionForeignKey = "FK_nomenclature_group_memberships_domain_objects_PositionId";
    public const string SetForeignKey = "FK_nomenclature_group_memberships_nomenclature_group_sets_Posi~";
    public const string DeletionConflict = "Нельзя удалить запись — сначала снимите её назначения в локальные группы номенклатуры.";

    private NomenclatureGroupMembership() { }

    public Guid PositionId { get; private set; }
    public Guid GroupId { get; private set; }

    public static NomenclatureGroupMembership Create(Guid positionId, Guid groupId) =>
        new() { PositionId = positionId, GroupId = groupId };
}
