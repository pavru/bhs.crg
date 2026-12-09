using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Modules;

public sealed class DocumentTypeCapabilities(ModuleRegistry modules) : IDocumentTypeCapabilities
{
    public bool IsSystemManaged(DocumentType type)
    {
        if (CoreRecordTypes.All.Any(spec => (spec.CanonicalId is null || spec.CanonicalId == type.Id)
            && Matches(type, spec.Module, spec.Code)))
            return true;

        var owner = FindOwner(type.Module);
        return owner?.RecordTypes.Any(spec => Matches(type, owner.Code, spec.Code)) == true;
    }

    private IAppModule? FindOwner(string code) =>
        modules.Find(code) ?? modules.Disabled.FirstOrDefault(module =>
            string.Equals(module.Code, code, StringComparison.OrdinalIgnoreCase));

    private static bool Matches(DocumentType type, string module, string code) =>
        string.Equals(module, type.Module, StringComparison.OrdinalIgnoreCase)
        && string.Equals(code, type.Code, StringComparison.OrdinalIgnoreCase);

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
