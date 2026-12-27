using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.Documents;

/// <summary>Поле эффективной схемы, значение которого собирается из таблицы членства.</summary>
public sealed record ClassificationMembershipField(string Tree)
{
    public string Key => $"classification.groups.{Tree}";
    public string Title => "Группы";
    public string Type => "array";
    public Guid TypeId => ClassificationTrees.GroupTypeId;
    public bool ReferenceOnly => true;
    public bool Locked => true;

    public static ClassificationMembershipField Nomenclature { get; } = new(ClassificationTrees.Nomenclature);

    public static Dictionary<Guid, ClassificationMembershipField[]> ForTypes(IReadOnlyList<DocumentType> types)
    {
        if (!types.Any(type => type.Id == ClassificationTrees.GroupTypeId)) return [];
        var work = CoreDirectories.ReferenceFamily(types, CoreRecordTypes.WorkTypeCode);
        var nomenclature = RoleResolution.Role(FunctionalTag.RoleNomenclature, types);
        var result = new Dictionary<Guid, ClassificationMembershipField[]>();
        foreach (var type in types.Where(RoleResolution.IsDirectory))
        {
            var fields = new List<ClassificationMembershipField>();
            if (work?.ContainsKey(type.Id) == true) fields.Add(CoreRecordTypes.WorkTypeMembership);
            if (nomenclature.Root is not null && nomenclature.Family.ContainsKey(type.Id)) fields.Add(Nomenclature);
            if (fields.Count > 0) result.Add(type.Id, [.. fields]);
        }
        return result;
    }
}
