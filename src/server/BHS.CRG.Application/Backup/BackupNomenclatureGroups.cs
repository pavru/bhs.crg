namespace BHS.CRG.Application.Backup;

public sealed record BackupNomenclatureGroups(
    BackupNomenclatureGroup[] Groups, BackupNomenclatureGroupSet[] Sets, BackupNomenclatureMembership[] Memberships,
    int? Format = null);

public sealed record BackupNomenclatureGroup(Guid Id, string Name, Guid? ParentId, bool Archived);
public sealed record BackupNomenclatureGroupSet(Guid PositionId);
public sealed record BackupNomenclatureMembership(Guid PositionId, Guid GroupId);
