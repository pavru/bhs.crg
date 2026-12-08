namespace BHS.CRG.Application.Backup;

public sealed record BackupWorkTypeGroups(
    BackupWorkTypeGroup[] Groups,
    BackupWorkTypeGroupSet[] Sets,
    BackupWorkTypeGroupMembership[] Memberships,
    int? Format = null);

public sealed record BackupWorkTypeGroup(Guid Id, string Name, Guid? ParentId, bool Archived);
public sealed record BackupWorkTypeGroupSet(Guid WorkTypeId);
public sealed record BackupWorkTypeGroupMembership(Guid WorkTypeId, Guid GroupId);
