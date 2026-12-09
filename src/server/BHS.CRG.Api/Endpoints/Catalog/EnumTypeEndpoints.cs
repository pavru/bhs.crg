using BHS.CRG.Api.Auth;
using BHS.CRG.Modules;
using System.Text.Json;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Mediator;

namespace BHS.CRG.Api.Endpoints.Catalog;

public static class EnumTypeEndpoints
{
    public static void MapEnumTypeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/enum-types").RequireAuthorization(AppPolicies.Permission(CorePermissions.TypesRead));
        var admin = app.MapGroup("/api/enum-types").RequireAuthorization(AppPolicies.Permission(CorePermissions.TypesEdit));
        admin.MapClassificationTreeOptions();

        g.MapGet("/", async (IMediator m, AppDbContext db, CancellationToken ct) =>
        {
            var definitions = await m.Send(new ListEnumTypesQuery(), ct);
            var used = definitions.Any(type => type.Id == ClassificationTrees.EnumId)
                ? await db.DomainObjects.AsNoTracking().Where(group => group.CompositeTypeId == ClassificationTrees.GroupTypeId)
                    .Select(group => group.Data.RootElement.GetProperty(ClassificationTrees.TreeKey).GetString())
                    .Distinct().ToArrayAsync(ct)
                : [];
            return Results.Ok(definitions.Select(type => new
            {
                type.Id, type.Name, type.Code, type.Description, type.Values, type.Group, type.CreatedAt, type.UpdatedAt,
                type.Module, type.EditLevel, type.IsSystemManaged, type.DefinitionEditable,
                type.SupportsValueExtensions, type.ProtectedValueCodes, type.Version,
                UsedValueCodes = type.Id == ClassificationTrees.EnumId ? used : [],
            }));
        });

        admin.MapPost("/", async (EnumTypeRequest req, IMediator m) =>
            Results.Ok(await m.Send(new CreateEnumTypeCommand(
                req.Name, req.Code, req.Description, JsonDocument.Parse(req.Values)))));

        admin.MapPut("/{id:guid}", async (Guid id, EnumTypeRequest req, IMediator m) =>
            Results.Ok(await m.Send(new UpdateEnumTypeCommand(
                id, req.Name, req.Code, req.Description, JsonDocument.Parse(req.Values)))));

        admin.MapPut("/{id:guid}/group", async (Guid id, SetGroupRequest req, IMediator m)
            => Results.Ok(await m.Send(new SetEnumTypeGroupCommand(id, req.Group))));

        admin.MapDelete("/{id:guid}", async (Guid id, IMediator m) =>
        {
            try { await m.Send(new DeleteEnumTypeCommand(id)); return Results.NoContent(); }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });
    }

    record EnumTypeRequest(string Name, string Code, string? Description, string Values);
    record SetGroupRequest(string? Group);
}
