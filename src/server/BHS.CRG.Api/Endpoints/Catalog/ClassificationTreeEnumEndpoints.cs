using BHS.CRG.Api.Endpoints.Core;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Catalog;

internal static class ClassificationTreeEnumEndpoints
{
    internal static void MapClassificationTreeOptions(this RouteGroupBuilder admin)
    {
        var options = admin.MapGroup("/classification-tree/values");
        var managed = admin.MapGroup("/{id:guid}/values");
        managed.MapPost("/", (Guid id, ValueRequest value, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(id, value.Code, value.Label, Change.Add, http, db, ct));
        managed.MapPut("/", (Guid id, ValueRequest value, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(id, value.Code, value.Label, Change.Rename, http, db, ct));
        managed.MapDelete("/", (Guid id, string code, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(id, code, null, Change.Remove, http, db, ct));
        options.MapPost("/", (ValueRequest value, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(ClassificationTrees.EnumId, value.Code, value.Label, Change.Add, http, db, ct));
        options.MapPut("/", (ValueRequest value, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(ClassificationTrees.EnumId, value.Code, value.Label, Change.Rename, http, db, ct));
        options.MapDelete("/", (string code, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(ClassificationTrees.EnumId, code, null, Change.Remove, http, db, ct));
    }

    private static Task<IResult> ChangeAsync(Guid id, string? code, string? label, Change change,
        HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        var lockKey = id == ClassificationTrees.EnumId ? AdvisoryLockKeys.CustomClassificationTrees : AdvisoryLockKeys.ManagedEnumValues;
        return new DoorLock(db, lockKey).RunAsync(async () =>
        {
            var definition = await db.EnumTypes.SingleOrDefaultAsync(item => item.Id == id, ct);
            if (definition is null) return (Results.NotFound(), false);
            var services = http.HttpContext.RequestServices;
            if (!TypeOwner.IsCore(definition.Module)
                && services.GetService<ModuleRegistry>()?.IsEnabled(definition.Module) != true)
                return (Results.Forbid(), false);
            if (!definition.SupportsValueExtensions)
                return (Results.BadRequest(new { error = "Это перечисление не поддерживает отдельную правку значений." }), false);

            var declarations = services.GetService<FieldTypeDeclarations>() ?? FieldTypeDeclarations.Core;
            var spec = declarations.Enumerations.SingleOrDefault(item => item.Id == id);
            if (spec is null)
                return (Results.Conflict(new { error = "Доверенное объявление перечисления недоступно." }), false);
            FieldTypeProjector.EnsureManaged(definition, spec);
            if (!RecordSeen.Matches(definition.Version!, seen))
                return (Results.Conflict(new { error = RecordSeen.Moved }), false);

            var values = FieldTypePolicy.Validate(definition, spec).ToList();
            var normalizedCode = code?.Trim() ?? "";
            var normalizedLabel = label?.Trim() ?? "";
            if (normalizedCode.Length == 0 || (change != Change.Remove && normalizedLabel.Length == 0))
                return (Results.BadRequest(new { error = "Укажите код и название значения." }), false);

            var index = values.FindIndex(value => string.Equals(value.Code, normalizedCode, StringComparison.OrdinalIgnoreCase));
            if (change == Change.Add)
            {
                if (index >= 0) return (Results.Conflict(new { error = "Значение с таким кодом уже есть." }), false);
                values.Add(new EnumValue(normalizedCode, normalizedLabel));
            }
            else
            {
                if (index < 0 || values[index].Code != normalizedCode) return (Results.NotFound(), false);
                if (spec.Values.Any(value => value.Code == normalizedCode))
                    return (Results.BadRequest(new { error = "Системное значение защищено." }), false);

                if (change == Change.Remove)
                {
                    if (id == ClassificationTrees.EnumId && await HasGroupsAsync(db, normalizedCode, ct))
                        return (Results.Conflict(new { error = "Дерево содержит действующие или архивные группы." }), false);
                    values.RemoveAt(index);
                }
                else
                {
                    values[index] = values[index] with { Label = normalizedLabel };
                }
            }

            definition.Update(definition.Name, definition.Code, definition.Description, FieldTypePolicy.ValuesJson(values));
            await db.SaveChangesAsync(ct);
            return (Results.Ok(definition), true);
        }, ct);
    }

    private static async Task<bool> HasGroupsAsync(AppDbContext db, string code, CancellationToken ct)
    {
        return await db.DomainObjects.AnyAsync(group => group.CompositeTypeId == ClassificationTrees.GroupTypeId
            && group.Data.RootElement.GetProperty(ClassificationTrees.TreeKey).GetString() == code, ct);
    }

    private sealed record ValueRequest(string? Code, string? Label);
    private enum Change { Add, Rename, Remove }
}
