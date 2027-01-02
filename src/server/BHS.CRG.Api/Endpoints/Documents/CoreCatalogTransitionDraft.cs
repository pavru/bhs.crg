using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Settings;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Documents;

internal sealed record TransitionDecisionInput(string Value, Guid? UnitId);
internal sealed record TransitionDecisionCommand(Guid OperationId, TransitionDecisionInput?[]? Decisions)
{
    internal bool IsValid() => OperationId != Guid.Empty && Decisions is { Length: > 0 }
        && Decisions.All(decision => !string.IsNullOrWhiteSpace(decision?.Value))
        && Decisions.Select(decision => decision!.Value).Distinct(StringComparer.Ordinal).Count() == Decisions.Length;
}

internal sealed class CoreCatalogTransitionDraft(AppDbContext db, Guid userId, string catalog)
{
    private string DraftKey => $"unf02:draft:{catalog}:{userId:N}";

    internal async Task<Draft> ReadAsync(CancellationToken ct) =>
        (await ReadState(DraftKey, ct))?.Data.Deserialize<Draft>() ?? Draft.Empty;

    internal async Task<IResult?> ReplayAsync(TransitionDecisionCommand command, string seen, CancellationToken ct)
    {
        var prior = (await ReadState(ReceiptKey(command.OperationId), ct))?.Data.Deserialize<Receipt>();
        if (prior is null) return null;
        return prior.Catalog == catalog && prior.Seen == seen && prior.Input.SequenceEqual(command.Decisions!)
            ? Results.Ok(prior.Result)
            : Results.Conflict(new { error = "Эта команда уже принята с другим содержимым." });
    }

    internal async Task<IResult> SaveAsync(CoreCatalogTransition proposal, TransitionDecisionCommand command, string seen,
        CancellationToken ct)
    {
        var row = await db.ServiceState.SingleOrDefaultAsync(state => state.Key == DraftKey, ct);
        var draft = row?.Data.Deserialize<Draft>() ?? Draft.Empty;
        if (seen != draft.Version(proposal)) return Changed();
        if (!proposal.CanSelectUnits) return Changed();

        var groups = proposal.Groups.Where(group => group.State != "ambiguous-field")
            .ToDictionary(group => group.Value, StringComparer.Ordinal);
        var additions = new List<SavedDecision>();
        foreach (var input in command.Decisions!)
        {
            if (!groups.TryGetValue(input!.Value, out var group) || !TryTarget(group, input.UnitId, out var unitVersion))
                return Results.BadRequest(new { error = "Выберите допустимое решение для текущей группы единиц." });
            if (command.Decisions.Length > 1 && group.State != "unique")
                return Results.BadRequest(new { error = "Массово можно подтвердить только однозначные замены." });
            additions.AddRange(group.Cards.Select(card => new SavedDecision(
                new(card.Id, card.Field, group.Value, input.UnitId), card.Version, unitVersion)));
        }

        var decisions = (draft.RootId == proposal.RootId ? draft.Items : []).ToDictionary(item => Key(item.Decision));
        foreach (var item in additions) decisions[Key(item.Decision)] = item;
        var next = new Draft(proposal.RootId, Guid.NewGuid(), [.. decisions.Values]);
        var data = JsonSerializer.SerializeToDocument(next);
        if (row is null) db.ServiceState.Add(ServiceStateEntity.Create(DraftKey, data));
        else row.Update(data);

        var result = new SavedReceipt(command.OperationId, next.Version(proposal), additions.Count);
        db.ServiceState.Add(ServiceStateEntity.Create(ReceiptKey(command.OperationId),
            JsonSerializer.SerializeToDocument(new Receipt(catalog, seen, command.Decisions, result))));
        await db.SaveChangesAsync(ct);
        return Results.Ok(result);
    }

    internal static IResult Changed() => Results.Conflict(new { error = "Сверка или черновик изменились. Повторите чтение." });

    private Task<ServiceStateEntity?> ReadState(string key, CancellationToken ct) =>
        db.ServiceState.AsNoTracking().SingleOrDefaultAsync(state => state.Key == key, ct);

    private string ReceiptKey(Guid operationId) => $"unf02:receipt:{Convert.ToBase64String([.. userId.ToByteArray(), .. operationId.ToByteArray()])}";

    private static (Guid, string) Key(TransitionDecision decision) => (decision.CardId, decision.Field);

    private static bool TryTarget(TransitionUnitGroup group, Guid? id, out string? version)
    {
        version = group.Candidates.FirstOrDefault(candidate => candidate.Id == id)?.Version;
        return group.State switch
        {
            "unique" or "ambiguous" => version is not null,
            "missing" => id is null,
            _ => false,
        };
    }

    internal sealed record Draft(Guid? RootId, Guid Revision, SavedDecision[] Items)
    {
        internal static Draft Empty { get; } = new(null, Guid.Empty, []);

        internal string Version(CoreCatalogTransition proposal) => Revision == Guid.Empty
            ? proposal.Version : $"{proposal.Version}-{Revision:N}";

        internal CoreCatalogTransition View(CoreCatalogTransition proposal) => proposal with
        {
            Version = Version(proposal), Decisions = [.. Current(proposal).Select(item => item.Decision)],
        };

        internal IEnumerable<SavedDecision> Current(CoreCatalogTransition proposal)
        {
            if (Items.Length == 0 || RootId != proposal.RootId || !proposal.CanSelectUnits) yield break;
            var prior = Items.ToDictionary(item => Key(item.Decision));
            foreach (var group in proposal.Groups)
            foreach (var card in group.Cards)
            {
                if (prior.TryGetValue((card.Id, card.Field), out var item) && item.Decision.Value == group.Value
                    && item.CardVersion == card.Version && TryTarget(group, item.Decision.UnitId, out var unitVersion)
                    && item.UnitVersion == unitVersion)
                    yield return item;
            }
        }
    }

    internal sealed record SavedDecision(TransitionDecision Decision, string CardVersion, string? UnitVersion);
    private sealed record SavedReceipt(Guid OperationId, string Version, int Count);
    private sealed record Receipt(string Catalog, string Seen, TransitionDecisionInput?[] Input, SavedReceipt Result);
}
