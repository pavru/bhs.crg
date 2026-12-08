using BHS.CRG.Api.Endpoints.Core;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Application.Common;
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
        options.MapPost("/", (ValueRequest value, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(value.Code, value.Label, Change.Add, http, db, ct));
        options.MapPut("/", (ValueRequest value, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(value.Code, value.Label, Change.Rename, http, db, ct));
        options.MapDelete("/", (string code, HttpRequest http, AppDbContext db, CancellationToken ct) =>
            ChangeAsync(code, null, Change.Remove, http, db, ct));
    }

    private static Task<IResult> ChangeAsync(string? code, string? label, Change change,
        HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (RecordIfMatch.Refuse(http, out var seen) is { } refusal) return Task.FromResult(refusal);
        return new DoorLock(db, AdvisoryLockKeys.CustomClassificationTrees).RunAsync(async () =>
        {
            var definition = await db.EnumTypes.SingleAsync(item => item.Id == ClassificationTrees.EnumId, ct);
            if (!RecordSeen.Matches(definition.Version!, seen))
                return (Results.Conflict(new { error = RecordSeen.Moved }), false);

            var values = ClassificationTreeEnum.ReadValidatedOptions(definition).ToList();
            var normalizedCode = code?.Trim() ?? "";
            var normalizedLabel = label?.Trim() ?? "";
            if (normalizedCode.Length == 0 || (change != Change.Remove && normalizedLabel.Length == 0))
                return (Results.BadRequest(new { error = "Укажите код и название дерева." }), false);

            var index = values.FindIndex(value => string.Equals(value.Code, normalizedCode, StringComparison.OrdinalIgnoreCase));
            if (change == Change.Add)
            {
                if (index >= 0) return (Results.Conflict(new { error = "Дерево с таким кодом уже есть." }), false);
                values.Add(new ClassificationTrees.Option(normalizedCode, normalizedLabel));
            }
            else
            {
                if (index < 0 || values[index].Code != normalizedCode) return (Results.NotFound(), false);
                if (ClassificationTrees.IsSystem(normalizedCode))
                    return (Results.BadRequest(new { error = "Системное значение дерева защищено." }), false);

                if (change == Change.Remove)
                {
                    if (await HasGroupsAsync(db, normalizedCode, ct))
                        return (Results.Conflict(new { error = "Дерево содержит действующие или архивные группы." }), false);
                    values.RemoveAt(index);
                }
                else
                {
                    values[index] = values[index] with { Label = normalizedLabel };
                }
            }

            definition.Update(definition.Name, definition.Code, definition.Description, ClassificationTrees.OptionsJson(values));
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
