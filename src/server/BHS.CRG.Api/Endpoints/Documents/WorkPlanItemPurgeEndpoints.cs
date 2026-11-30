using System.Data;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Persistence;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Api.Endpoints.Documents;

internal static class WorkPlanItemPurgeEndpoints
{
    /// <summary>
    /// Исключение из If-Match (Plan-30): позиции — неизменяемые ключи без версии.
    /// Подтверждается текущее число позиций. Повторный скан и удаление идут в одной транзакции.
    /// </summary>
    public static void Map(RouteGroupBuilder purge) =>
        purge.MapPost("/{id:guid}/plan-items/purge", PurgeAsync);

    private static async Task<IResult> PurgeAsync(
        Guid id, PurgePlanItemsRequest req, IMediator mediator, AppDbContext db, CancellationToken ct)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            // В чужой транзакции скан использует пределы вызывающего.
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'; SET LOCAL statement_timeout = '60s'", ct);
            var removed = await mediator.Send(new PurgeWorkPlanItemsCommand(id, req.PlanItems), ct);
            await transaction.CommitAsync(ct);
            return Results.Ok(removed);
        }
        catch (NotFoundException) { return Results.NotFound(); }
        catch (ConflictException ex)
        {
            return Results.Conflict(new
            {
                error = ex.Message,
                planItemsPurge = (ex as WorkPlanItemPurgeConflict)?.Impact is { } impact ? Offer(impact) : null,
            });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } pg)
        {
            return RecordRefusal.HeldByConstraint(pg.ConstraintName,
                "Позиции перечня не удалены: на них ссылается внешний ключ базы");
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException
            || (ex is DbUpdateException ? ex.InnerException : ex) is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable })
        {
            return Results.Conflict(new
            {
                error = "Позиции перечня или связи с ними изменялись одновременно. Ничего не удалено. Повторите обычное удаление, чтобы сверить позиции.",
            });
        }
    }

    public static PlanItemsPurgeOffer Offer(WorkPlanItemPurgeImpact impact) =>
        new(impact.PlanItems, impact.Constructions, impact.Release.References, impact.Release.Untraceable,
            [.. impact.Release.Holders.Select(h => new PurgeHolder(h.Owner, h.What, h.Rows, h.Documents, h.Traceable))]);
}

internal sealed record PurgePlanItemsRequest(int PlanItems);

internal sealed record PlanItemsPurgeOffer(
    int PlanItems, int Constructions, int References, int Untraceable, IReadOnlyList<PurgeHolder> Holders);
