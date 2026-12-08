using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;
using Mediator;

namespace BHS.CRG.Api.Endpoints.Documents;

internal static class ModuleCatalogEditors
{
    internal static Dictionary<Guid, ModuleCatalogEditor> For(ModuleRegistry modules, IReadOnlyList<DocumentType> types)
    {
        var registrations = new Dictionary<Guid, ModuleCatalogEditor>();
        foreach (var module in modules.Enabled.Concat(modules.Disabled))
            foreach (var record in module.RecordTypes)
            {
                if (record.CatalogEditor is not { } editor || CoreDirectories.Family(types, record.Code) is not { } family
                    || !family.Values.Any(type => type.Code == record.Code && type.Module == module.Code)) continue;
                foreach (var type in family.Values)
                    registrations.TryAdd(type.Id, editor);
            }
        return registrations;
    }

    internal static async Task<IResult?> RefuseCommonPathAsync(Guid? recordId, Guid? typeId,
        IMediator mediator, IRepository<DocumentType> types, ModuleRegistry modules, CancellationToken ct)
    {
        // Пока модуль не объявил предметный редактор, его экземпляры следуют обычной политике.
        if (!modules.Enabled.Concat(modules.Disabled).Any(m => m.RecordTypes.Any(type => type.CatalogEditor is not null))) return null;
        var id = typeId ?? (recordId is { } record ? (await mediator.Send(new GetCommonDataEntryQuery(record), ct))?.CompositeTypeId : null);
        if (id is null || !For(modules, await types.GetAllAsync(ct)).ContainsKey(id.Value)) return null;
        return Results.Conflict(new { error = "Запись изменяется через предметный редактор своего модуля." });
    }
}
