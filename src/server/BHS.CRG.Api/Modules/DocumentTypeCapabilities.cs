using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Modules;

public sealed class DocumentTypeCapabilities(ModuleRegistry modules) : IDocumentTypeCapabilities
{
    public bool IsSystemManaged(DocumentType type)
    {
        if (TypeOwner.IsCore(type.Module) && type.EditLevel == SchemaEditLevel.Extendable
            && RoleResolution.IsDirectory(type) && SchemaTags.SchemaHasTypeTag(type.Schema, FunctionalTag.RoleNomenclature))
            return true;

        if (CoreRecordTypes.All.Any(spec => (spec.CanonicalId is null || spec.CanonicalId == type.Id)
            && Matches(type, spec.Module, spec.Code, spec.Kind, spec.Storage, spec.Level)))
            return true;

        var owner = FindOwner(type.Module);
        return owner?.RecordTypes.Any(spec =>
            Matches(type, owner.Code, spec.Code, ModuleTypeProjector.Kind(spec.Kind),
                ModuleTypeProjector.Storage(spec.Storage), ModuleTypeProjector.Level(spec.Level))) == true;
    }

    private IAppModule? FindOwner(string code) =>
        modules.Find(code) ?? modules.Disabled.FirstOrDefault(module =>
            string.Equals(module.Code, code, StringComparison.OrdinalIgnoreCase));

    // При пропуске проекции код может занять пользовательский тип. Его носитель и режим
    // остаются SharedObject/Open, а у всех объявлений с пропуском проекция задаёт иные значения.
    private static bool Matches(DocumentType type, string module, string code, DocumentTypeKind kind,
        TypeStorage storage, SchemaEditLevel level) =>
        string.Equals(module, type.Module, StringComparison.OrdinalIgnoreCase)
        && string.Equals(code, type.Code, StringComparison.OrdinalIgnoreCase)
        && type.Kind == kind && type.Storage == storage && type.EditLevel == level;

    public bool SupportsAcceptance(DocumentType type)
    {
        if (type.EditLevel != SchemaEditLevel.Extendable) return false;
        var owner = FindOwner(type.Module);
        var storage = type.Storage == TypeStorage.ModuleTable ? ModuleStorage.ModuleTable : ModuleStorage.SharedObject;
        return owner?.RecordTypes.Any(declared =>
            declared.AcceptanceFields && declared.Level == ModuleSchemaLevel.Extendable && declared.Storage == storage
            && string.Equals(declared.Code, type.Code, StringComparison.OrdinalIgnoreCase)) == true;
    }
}
