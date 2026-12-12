using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Access;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed class ExtraAssignmentGate(IModuleUser user, AssignmentGate assignments)
{
    internal async Task<string?> RefusalAsync(Guid site, CancellationToken ct)
    {
        if (await user.HasAsync(WorkModule.DailyAssignmentAll, ct))
            return null;
        return await user.HasAsync(WorkModule.Assign, ct)
            ? await assignments.RefusalAsync(site, ct)
            : "Нет права управлять дополнительными заданиями.";
    }

    internal async Task EnsureAsync(Guid site, CancellationToken ct)
    {
        if (await RefusalAsync(site, ct) is { } refusal)
            throw new ForbiddenException(refusal);
    }
}
