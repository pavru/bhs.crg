using System.Data;
using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Documents;

internal static class CoreCatalogTransitionEndpoint
{
    internal static async Task<IResult> ReadAsync(string catalog, ClaimsPrincipal user,
        DataAccessResolver resolver, IMediator mediator, AppDbContext db, CancellationToken ct)
    {
        var subjectPermission = catalog switch
        {
            "nomenclature" => NomenclatureIntakeEndpoints.Permission,
            "work-types" => CorePermissions.WorkTypesEdit,
            _ => null,
        };
        if (subjectPermission is null) return Results.NotFound();

        var access = await resolver.ForAsync(user, ct);
        if (!access.Allows(subjectPermission)) return Results.Forbid();

        // The schema, rows and candidate lists must describe one database snapshot.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var proposal = await mediator.Send(new CoreCatalogTransitionQuery(
            catalog == "nomenclature" ? CoreRecordTypes.Nomenclature : CoreRecordTypes.WorkType,
            access, access.Allows(CorePermissions.UnitsEdit)), ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(proposal);
    }
}
