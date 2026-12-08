namespace BHS.CRG.Domain.Catalog;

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
