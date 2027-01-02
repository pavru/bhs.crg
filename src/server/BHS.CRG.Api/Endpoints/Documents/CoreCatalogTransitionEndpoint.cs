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
        var proposal = await ReadProposal(catalog, access, mediator, ct);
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

        try
        {
            return await SaveInSnapshot(catalog, command, seen, userId, access, mediator, db, ct);
        }
        catch (Exception ex) when (ConcurrentDraftWrite(ex))
        {
            db.ChangeTracker.Clear();
            try { return await SaveInSnapshot(catalog, command, seen, userId, access, mediator, db, ct); }
            catch (Exception retry) when (ConcurrentDraftWrite(retry)) { return CoreCatalogTransitionDraft.Changed(); }
        }
    }

    private static async Task<IResult> SaveInSnapshot(string catalog, TransitionDecisionCommand command, string seen,
        Guid userId, DataAccess access, IMediator mediator, AppDbContext db, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var store = new CoreCatalogTransitionDraft(db, userId, catalog);
        var replay = await store.ReplayAsync(command, seen, ct);
        if (replay is not null) return replay;

        var proposal = await ReadProposal(catalog, access, mediator, ct);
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

    private static ValueTask<CoreCatalogTransition> ReadProposal(string catalog, DataAccess access, IMediator mediator,
        CancellationToken ct) => mediator.Send(new CoreCatalogTransitionQuery(
        catalog == "nomenclature" ? CoreRecordTypes.Nomenclature : CoreRecordTypes.WorkType,
        access, access.Allows(CorePermissions.UnitsEdit)), ct);
}
