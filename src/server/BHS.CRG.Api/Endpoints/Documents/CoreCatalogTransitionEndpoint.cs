using System.Data;
using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Api.Endpoints.Documents;

internal static class CoreCatalogTransitionEndpoint
{
    internal static async Task<IResult> ReadAsync(string catalog, ClaimsPrincipal user,
        DataAccessResolver resolver, IMediator mediator, AppDbContext db, CancellationToken ct)
    {
        var subjectPermission = SubjectPermission(catalog);
        if (subjectPermission is null) return Results.NotFound();

        var access = await resolver.ForAsync(user, ct);
        if (access.UserId is not { } userId || !access.Allows(subjectPermission)) return Results.Forbid();

        // The schema, rows and candidate lists must describe one database snapshot.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var proposal = await mediator.Send(ProposalQuery(catalog, access), ct);
        if (proposal.CanSelectUnits)
        {
            var draft = await new CoreCatalogTransitionDraft(db, userId, catalog).ReadAsync(ct);
            proposal = draft.View(proposal);
        }
        await transaction.CommitAsync(ct);
        return Results.Ok(proposal);
    }

    internal static async Task<IResult> SaveAsync(string catalog, TransitionDecisionCommand command, HttpRequest request,
        DataAccessResolver resolver, IMediator mediator, AppDbContext db, CancellationToken ct)
    {
        var subjectPermission = SubjectPermission(catalog);
        if (subjectPermission is null) return Results.NotFound();
        var access = await resolver.ForAsync(request.HttpContext.User, ct);
        if (access.UserId is not { } userId || !access.Allows(subjectPermission) || !access.Allows(CorePermissions.UnitsEdit))
            return Results.Forbid();
        if (!TryVersion(request.Headers.IfMatch.ToString(), out var seen))
            return Results.BadRequest(new { error = "Укажите версию сверки из поля version в заголовке If-Match." });
        if (!command.IsValid()) return Results.BadRequest(new { error = "Укажите команду и разные группы единиц." });

        var store = new CoreCatalogTransitionDraft(db, userId, catalog);
        var query = ProposalQuery(catalog, access);
        try
        {
            return await SaveInSnapshot(store, command, seen, query, mediator, db, ct);
        }
        catch (Exception ex) when (ConcurrentDraftWrite(ex))
        {
            db.ChangeTracker.Clear();
            try { return await SaveInSnapshot(store, command, seen, query, mediator, db, ct); }
            catch (Exception retry) when (ConcurrentDraftWrite(retry)) { return CoreCatalogTransitionDraft.Changed(); }
        }
    }

    private static async Task<IResult> SaveInSnapshot(CoreCatalogTransitionDraft store, TransitionDecisionCommand command,
        string seen, CoreCatalogTransitionQuery query, IMediator mediator, AppDbContext db, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var replay = await store.ReplayAsync(command, seen, ct);
        if (replay is not null) return replay;

        var proposal = await mediator.Send(query, ct);
        var result = await store.SaveAsync(proposal, command, seen, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private static bool TryVersion(string header, out string version)
    {
        version = header.Trim();
        if (version.Length >= 2 && version[0] == '"' && version[^1] == '"') version = version[1..^1];
        return version.Length switch
        {
            64 => version.All(char.IsAsciiHexDigitLower),
            97 => version[64] == '-' && version[..64].All(char.IsAsciiHexDigitLower)
                && version[65..].All(char.IsAsciiHexDigitLower),
            _ => false,
        };
    }

    private static bool ConcurrentDraftWrite(Exception exception) =>
        exception.GetBaseException() is PostgresException
        { SqlState: PostgresErrorCodes.SerializationFailure }
        or PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_service_state_Key" };

    private static string? SubjectPermission(string catalog) => catalog switch
    {
        "nomenclature" => CorePermissions.CatalogEdit,
        "work-types" => CorePermissions.WorkTypesEdit,
        _ => null,
    };

    private static CoreCatalogTransitionQuery ProposalQuery(string catalog, DataAccess access) => new(
        catalog == "nomenclature" ? CoreRecordTypes.Nomenclature : CoreRecordTypes.WorkType,
        access, access.Allows(CorePermissions.UnitsEdit));
}
