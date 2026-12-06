using System.Data;
using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Infrastructure.Persistence.Configurations;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Onec;

internal sealed class OnecMatchTargets(AppDbContext db, ResolvedRole role, IReadOnlyList<DocumentType> types)
{
    internal sealed record Summary(Guid LocalPositionId, string Status, string? Name, string? Type);

    internal static async Task<OnecMatchTargets> LoadAsync(AppDbContext db, CancellationToken ct)
    {
        var types = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        return new(db, RoleResolution.Role(FunctionalTag.RoleNomenclature, types), types);
    }

    private IQueryable<DomainObject> Records(RecordsFor purpose)
    {
        var ids = types.Where(type => role.Family.ContainsKey(type.Id) && RoleResolution.IsDirectory(type))
            .Select(type => type.Id).ToArray();
        var records = db.DomainObjects.AsNoTracking().Where(row =>
            row.Facet == null && row.ScopeLevel == CatalogScope.System && ids.Contains(row.CompositeTypeId));
        return purpose.HidesArchive() ? records.Where(row => row.ArchivedAt == null) : records;
    }

    internal async Task<Dictionary<Guid, Summary>> SummariesAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var records = await Records(RecordsFor.Display).Where(row => ids.Contains(row.Id))
            .Select(row => new { row.Id, row.DisplayName, row.ArchivedAt, row.CompositeTypeId }).ToListAsync(ct);
        return records.ToDictionary(row => row.Id, row => new Summary(row.Id,
            row.ArchivedAt is null ? "eligible" : "archived", row.DisplayName, role.Family[row.CompositeTypeId]));
    }

    internal static Summary? GetSummary(Dictionary<Guid, Summary>? summaries, Guid? positionId) =>
        summaries is not null && positionId is { } id
            ? summaries.GetValueOrDefault(id) ?? new(id, "unavailable", null, null)
            : null;

    internal async Task<IResult?> RefuseTargetAsync(Guid id, CancellationToken ct)
    {
        if (role.Root is null) return OnecMatchEndpoints.Conflict("target-role-unavailable");
        return await Records(RecordsFor.Choice).AnyAsync(row => row.Id == id, ct)
            ? null : OnecMatchEndpoints.Conflict("target-ineligible");
    }

    internal static async Task<IResult> SearchAsync(string? q, int? offset, int? limit,
        AppDbContext db, TagCatalog tags, ISender sender, CancellationToken ct)
    {
        if (!OnecNomenclatureQueries.PageIsValid(offset, limit)) return OnecNomenclatureQueries.InvalidPage();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var targets = await LoadAsync(db, ct);
        if (!targets.HasRole) return OnecMatchEndpoints.Conflict("target-role-unavailable");
        return await targets.PageAsync(q, offset, limit, tags, sender, ct);
    }

    private bool HasRole => role.Root is not null;

    private async Task<IResult> PageAsync(string? q, int? offset, int? limit,
        TagCatalog tags, ISender sender, CancellationToken ct)
    {
        var rows = Records(RecordsFor.Choice);
        var needle = q?.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (!string.IsNullOrEmpty(needle))
        {
            var pattern = "%" + needle.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
            rows = rows.Where(row => EF.Functions.ILike(
                EF.Property<string>(row, DomainObjectConfiguration.SearchText), pattern, "!"));
        }
        var page = await rows.OrderBy(row => row.DisplayName).ThenBy(row => row.Id)
            .Skip(offset ?? 0).Take((limit ?? OnecNomenclatureQueries.DefaultPageSize) + 1)
            .Select(row => new { row.Id, row.DisplayName, row.CompositeTypeId, row.Data }).ToListAsync(ct);
        var items = OnecNomenclatureQueries.TrimPage(page, offset, limit, out var nextOffset);
        var article = FieldKey(tags, FunctionalTag.NomenclatureArticle);
        var unit = FieldKey(tags, FunctionalTag.NomenclatureUnit);
        var unitIds = items.Select(row => UnitId(Field(row.Data.RootElement, unit))).OfType<Guid>().Distinct().ToArray();
        var unitNames = await UnitNamesAsync(unitIds, sender, ct);
        return Results.Ok(new
        {
            items = items.Select(row => new
            {
                row.Id, name = row.DisplayName, type = role.Family[row.CompositeTypeId],
                article = CoreDirectories.Text(row.Data.RootElement, article),
                unit = UnitName(Field(row.Data.RootElement, unit), unitNames)
            }),
            nextOffset
        });
    }

    private async Task<Dictionary<Guid, string?>> UnitNamesAsync(Guid[] ids, ISender sender, CancellationToken ct)
    {
        if (ids.Length == 0 || CoreDirectories.Family(types, CoreRecordTypes.UnitCode) is not { } family) return [];
        var units = await sender.Send(new CommonDataRefsByIdsQuery(family.Keys.ToArray(), ids), ct);
        return units.ToDictionary(row => row.Id, row => row.DisplayName);
    }

    private static Guid? UnitId(JsonElement? value) => value is { } unit ? CatalogRefs.EntryId(unit) : null;

    private static string? UnitName(JsonElement? value, Dictionary<Guid, string?> names)
    {
        if (UnitId(value) is { } id && names.GetValueOrDefault(id) is { } name) return name;
        if (value is not { } item || item.ValueKind != JsonValueKind.Object) return Text(value);
        return Text(Field(item, "displayName")) ?? Text(Field(item, "Наименование"));
    }

    private static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private string? FieldKey(TagCatalog tags, string code) =>
        tags.Find(code) is { } tag ? RoleResolution.Field(role, tag, types).DirectKey : null;

    private static JsonElement? Field(JsonElement data, string? key) =>
        key is not null && data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value)
            ? value : null;
}
