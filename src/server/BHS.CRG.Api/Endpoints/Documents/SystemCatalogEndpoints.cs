using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Endpoints.Core;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Documents;

internal static class SystemCatalogEndpoints
{
    internal const string DefaultEditor = "default";
    internal const string GroupEditor = "classification-group";

    internal static async Task<IResult> ListAsync(
        ClaimsPrincipal user, DataAccessResolver accessResolver, IMediator mediator,
        IRepository<DocumentType> types, AppDbContext db, ModuleRegistry modules, CancellationToken ct)
    {
        var access = await accessResolver.ForAsync(user, ct);
        var allTypes = await types.GetAllAsync(ct);
        var displayTypes = allTypes.Where(t => t.Kind == DocumentTypeKind.Composite || !t.IsAbstract)
            .ToDictionary(t => t.Id);
        var doors = OwnDoorTypes.Select(allTypes);
        var records = await mediator.Send(new ListCommonDataEntriesQuery(
            RecordsFor.Display, CatalogScope.System), ct);
        var visible = records.Where(r => r.ScopeId == null && displayTypes.ContainsKey(r.CompositeTypeId)).ToArray();
        var groupRows = visible.Where(r => r.CompositeTypeId == ClassificationTrees.GroupTypeId)
            .ToLookup(ClassificationTrees.GroupTree);
        var enumType = await db.EnumTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == ClassificationTrees.EnumId, ct);
        var trees = enumType is null || !displayTypes.ContainsKey(ClassificationTrees.GroupTypeId)
            ? []
            : ClassificationTreeEnum.ReadValidatedOptions(enumType).Select(t => new Tree(
                t.Code, t.Label, access.Allows(GroupPermission(t.Code)) ? GroupEditor : null)).ToArray();
        var groups = trees.SelectMany(tree =>
        {
            var nodes = groupRows[tree.Code].ToDictionary(r => r.Id);
            return nodes.Values.Select(row =>
            {
                var parentId = ClassificationTrees.ParentId(row);
                var parent = parentId is { } id ? nodes.GetValueOrDefault(id) : null;
                return new Group(row.Id, tree.Code, tree.Label, parentId, parent?.DisplayName,
                    ClassificationGroupRows.Path(row, nodes), row.IsArchived ? null : tree.CreateEditor);
            });
        }).ToArray();

        var moduleEditors = ModuleCatalogEditors.For(modules, allTypes);
        var restrictedUnits = access.Allows(CorePermissions.UnitsEdit) ? null : UnitCatalogWrites.Family(allTypes);
        var canPurge = access.Allows(CorePermissions.CatalogPurge);
        var editors = displayTypes.Values.ToDictionary(t => t.Id, type =>
            restrictedUnits?.ContainsKey(type.Id) == true ? null
                : Editor(type, access, doors.ByType.GetValueOrDefault(type.Id)?.Door, moduleEditors.GetValueOrDefault(type.Id)));
        var summaries = visible.Select(r => r.CompositeTypeId).Distinct().Select(id =>
        {
            var type = displayTypes[id];
            var managed = type.Id == ClassificationTrees.GroupTypeId || moduleEditors.ContainsKey(id);
            if (restrictedUnits?.ContainsKey(id) == true)
                return new TypeSummary(id, type.Code, type.Name, type.Kind, managed, null, null, null, null, false);
            var recordEditor = managed ? null : CommonEditor(access, doors.ByType.GetValueOrDefault(id)?.Door);
            var archiveEditor = TypeOwner.IsCore(type.Module) ? recordEditor : null;
            // Общий возврат работает и для записей со своей дверью, даже если доступен только core.catalog.edit.
            var unarchiveEditor = !managed && access.Allows(CorePermissions.CatalogEdit)
                ? recordEditor ?? DefaultEditor : recordEditor;
            return new TypeSummary(id, type.Code, type.Name, type.Kind, managed, editors[id],
                recordEditor, archiveEditor, unarchiveEditor, canPurge);
        });
        var createTypeIds = access.Allows(CorePermissions.TypesRead)
            ? editors.Where(row => row.Value is not null && !moduleEditors.ContainsKey(row.Key)).Select(row => row.Key).ToArray()
            : [];
        var workType = doors.ByCode.GetValueOrDefault(CoreRecordTypes.WorkTypeCode);
        var workTypeFamily = workType?.Types;
        var units = WorkTypeEndpoints.UnitTypes(allTypes);
        var workTypeFields = OwnDoorTypes.ReferenceFamily(doors, CoreRecordTypes.WorkTypeCode)?.ToDictionary(pair => pair.Key,
            pair => WorkTypeKeys.Of(pair.Value, allTypes, units)) ?? [];
        return Results.Ok(new
        {
            entries = visible.Select(entry => workTypeFields.TryGetValue(entry.CompositeTypeId, out var fields)
                ? WorkTypeEndpoints.WithFields(entry, fields) : CommonDataEntryDto.From(entry)).Select(RecordRequests.Elide),
            createTypeIds,
            types = summaries,
            workTypeRootId = workType?.RootId,
            workTypeTypeIds = workTypeFamily?.Keys.ToArray() ?? [],
            workTypeRecordTypeIds = workTypeFields.Keys.ToArray(),
            groups,
            trees,
        });
    }

    private static string? Editor(DocumentType type, DataAccess access, OwnDoorTypes.OwnDoor? ownDoor, ModuleCatalogEditor? moduleEditor)
    {
        if (type.Id == ClassificationTrees.GroupTypeId) return null;
        if (moduleEditor is not null)
            return access.EnabledModules.Contains(type.Module) && access.Allows(type.Module)
                && access.Allows(moduleEditor.Permission) ? moduleEditor.Key : null;
        if (!access.Allows(CorePermissions.TypesRead) || !TypeStorageRules.KeptInCommonTable(type)) return null;
        return CommonEditor(access, ownDoor);
    }

    private static string? CommonEditor(DataAccess access, OwnDoorTypes.OwnDoor? ownDoor) =>
        access.Allows(ownDoor?.Permission ?? CorePermissions.CatalogEdit) ? ownDoor?.TypeCode ?? DefaultEditor : null;

    private static string GroupPermission(string tree) => tree switch
    {
        ClassificationTrees.Nomenclature => NomenclatureIntakeEndpoints.Permission,
        ClassificationTrees.WorkType => CorePermissions.WorkTypesEdit,
        _ => CorePermissions.CatalogEdit,
    };

    private sealed record TypeSummary(
        Guid Id, string Code, string Name, DocumentTypeKind Kind, bool Managed, string? EditEditor,
        string? DeleteEditor, string? ArchiveEditor, string? UnarchiveEditor, bool CanPurgeBatch);

    private sealed record Tree(string Code, string Label, string? CreateEditor);

    private sealed record Group(
        Guid Id, string Tree, string TreeLabel, Guid? ParentId, string? ParentName, string[] Path, string? EditEditor);
}
