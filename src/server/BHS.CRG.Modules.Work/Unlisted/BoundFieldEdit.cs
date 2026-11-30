using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Unlisted;

internal static class BoundFieldEdit
{
    internal static async Task<UnlistedBinding> ResolveAsync(
        WorkDbContext db, FieldReportDelivery delivery, Report target, Guid sourceId, CancellationToken ct)
    {
        var source = await UnlistedAccess.Own(db, delivery.Access).AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == sourceId && row.BoundReportId == target.Id, ct)
            ?? throw new NotFoundException(ReportDesk.NotFoundText);
        delivery.EnsureDate(source.EmployeeId, source.Date);
        var binding = UnlistedPayload.Binding(source);
        if (binding.ConstructionId != target.ConstructionId || source.Date != target.Date || source.Shift != target.Shift)
            throw new ReportVersionConflictException();
        return binding;
    }

    internal static IReadOnlyList<ReportLineValues> Merge(
        Report target, UnlistedBinding binding, IReadOnlyList<ReportLineRequest>? requested)
    {
        var edits = requested ?? [];
        var permitted = binding.Lines.Select(line => line.TargetId).ToHashSet();
        var targetLines = target.Lines.ToDictionary(line => line.Id);
        if (edits.Any(edit => edit.Id is not { } id || !permitted.Contains(id) || !targetLines.ContainsKey(id))
            || edits.DistinctBy(edit => edit.Id).Count() != edits.Count)
            throw new InvalidRequestException("Правка по карте привязки применяется только к перенесённым строкам.");

        var updates = edits.Select((edit, index) => Update(edit, targetLines[edit.Id!.Value], index))
            .ToDictionary(line => line.Id);
        return target.Lines.OrderBy(line => line.Position).Select(line =>
            updates.GetValueOrDefault(line.Id) ?? UnlistedBindingLines.Copy(line)).ToArray();
    }

    private static ReportLineValues Update(ReportLineRequest request, ReportLine stored, int index)
    {
        var materials = stored.Materials.OrderBy(item => item.Position).ToArray();
        var updated = request with
        {
            WorkTypeId = request.WorkTypeId ?? stored.WorkTypeId,
            VariantId = request.WorkTypeId is null ? stored.VariantId : request.VariantId,
            SectionId = request.SectionId ?? stored.SectionId,
            Materials = request.Materials?.Select((item, position) =>
            {
                var previous = materials.ElementAtOrDefault(position);
                return item.NomenclatureId is null && previous is not null && ReportRules.Text(item.Note) == previous.Note
                    ? item with { NomenclatureId = previous.NomenclatureId } : item;
            }).ToArray(),
        };
        var values = ReportRequest.LineOf(updated, index);
        return values.Photos is null ? values : values with
        {
            Photos = [.. stored.Photos.Select(photo => new ReportPhotoValues(photo.Id, photo.OriginalName)),
                .. values.Photos.Where(photo => stored.Photos.All(existing => existing.Id != photo.Id))],
        };
    }
}
