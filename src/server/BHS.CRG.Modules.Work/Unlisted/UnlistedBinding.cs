using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Work.Data;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed record UnlistedBindingRequest(Guid ConstructionId, Guid ChangeId, Guid? TargetId, string? TargetVersion,
    string? HoursFrom, IReadOnlyList<UnlistedSectionChoice>? Sections);

internal sealed record UnlistedSectionChoice(Guid LineId, Guid? SectionId);

internal sealed record IdMatch(Guid SourceId, Guid TargetId);

internal sealed record UnlistedBinding(Guid SourceId, Guid ReportId, Guid ConstructionId, Guid ChangeId,
    IReadOnlyList<IdMatch> Lines, IReadOnlyList<IdMatch> Photos);

internal sealed record UnlistedTransfer(IReadOnlyList<ReportLineValues> Lines, IReadOnlyList<IdMatch> LineIds,
    IReadOnlyList<IdMatch> PhotoIds);

internal static class UnlistedBindingLines
{
    internal static async Task<UnlistedTransfer> ResolveAsync(ReportReads reads, UnlistedReport source, Report? target,
        IReadOnlyList<UnlistedSectionChoice>? sections, CancellationToken ct)
    {
        var original = UnlistedPayload.Lines(source);
        var sourceIds = original.Select(l => l.Values.Id).ToHashSet();
        sections ??= [];
        if (sections.Any(s => !sourceIds.Contains(s.LineId)) || sections.Select(s => s.LineId).Distinct().Count() != sections.Count)
            throw new InvalidRequestException("Выберите разделы только для известных строк отчёта без стройки.");
        if (original.Any(l => l.CustomName is not null))
            throw new InvalidRequestException("Для привязки строк со своим названием потребуется сопоставление с видом работ.");

        var usedLines = (await reads.LinesOfOtherReportsAsync(Guid.Empty, sourceIds, ct)).ToHashSet();
        var sectionsByLine = sections.ToDictionary(s => s.LineId);
        var lineIds = original.Select(l => new IdMatch(l.Values.Id,
            usedLines.Contains(l.Values.Id) ? Guid.NewGuid() : l.Values.Id)).ToArray();
        var finalLineOf = lineIds.ToDictionary(l => l.SourceId, l => l.TargetId);
        var photos = original.SelectMany(l => (l.Values.Photos ?? [])
            .Select(p => (Photo: p.Id, Line: finalLineOf[l.Values.Id]))).ToArray();
        var takenPhotos = (await reads.PhotosOfOtherLinesAsync(photos, ct)).ToHashSet();
        var photoIds = photos.Select(p => new IdMatch(p.Photo, takenPhotos.Contains(p.Photo) ? Guid.NewGuid() : p.Photo)).ToArray();
        var finalPhotoOf = photoIds.ToDictionary(p => p.SourceId, p => p.TargetId);
        var incoming = original.Select(l => l.Values with
        {
            Id = finalLineOf[l.Values.Id],
            SectionId = sectionsByLine.TryGetValue(l.Values.Id, out var section) ? section.SectionId : l.Values.SectionId,
            Photos = l.Values.Photos?.Select(p => p with { Id = finalPhotoOf[p.Id] }).ToArray(),
        }).ToArray();
        return new UnlistedTransfer([.. (target?.Lines ?? []).OrderBy(l => l.Position).Select(Copy), .. incoming], lineIds, photoIds);
    }

    private static ReportLineValues Copy(ReportLine line) => new(line.Id, line.WorkTypeId, line.VariantId, line.Volume,
        line.UnitId, line.SectionId, line.Location, line.Comment, line.IsCrew, line.Details,
        [.. line.Materials.OrderBy(m => m.Position).Select(m => new ReportMaterialValues(m.NomenclatureId, m.Note))],
        [.. line.Participants.Select(p => p.EmployeeId)], CrewRole: line.CrewRole);
}
