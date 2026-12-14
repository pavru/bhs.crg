using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed record UnlistedBindingRequest(Guid ConstructionId, Guid ChangeId, Guid? TargetId, string? TargetVersion,
    string? HoursFrom, IReadOnlyList<UnlistedSectionChoice>? Sections,
    IReadOnlyList<UnlistedWorkChoice>? WorkTypes, IReadOnlyList<UnlistedMaterialChoice>? Materials);

internal sealed record UnlistedSectionChoice(Guid LineId, Guid? SectionId);
internal sealed record UnlistedWorkChoice(Guid LineId, Guid WorkTypeId);
internal sealed record UnlistedMaterialChoice(Guid LineId, int MaterialIndex, Guid NomenclatureId);

internal sealed record IdMatch(Guid SourceId, Guid TargetId);

internal sealed record UnlistedBinding(Guid SourceId, Guid ReportId, Guid ConstructionId, Guid ChangeId,
    IReadOnlyList<IdMatch> Lines, IReadOnlyList<IdMatch> Photos);

internal sealed record UnlistedTransfer(IReadOnlyList<ReportLineValues> Lines, IReadOnlyList<IdMatch> LineIds,
    IReadOnlyList<IdMatch> PhotoIds, IReadOnlyList<string> OriginalTexts);

internal static class UnlistedBindingLines
{
    internal static async Task<UnlistedTransfer> ResolveAsync(ReportReads reads, UnlistedReport source, Report? target,
        UnlistedBindingRequest choice, IModuleCatalog catalog, CancellationToken ct)
    {
        var original = UnlistedPayload.Lines(source);
        var sourceIds = original.Select(l => l.Values.Id).ToHashSet();
        var sections = choice.Sections ?? [];
        if (sections.Any(s => !sourceIds.Contains(s.LineId)) || sections.Select(s => s.LineId).Distinct().Count() != sections.Count)
            throw new InvalidRequestException("Выберите разделы только для известных строк отчёта без стройки.");
        var workChoices = choice.WorkTypes ?? [];
        var materialChoices = choice.Materials ?? [];
        var workIds = original.Where(line => line.CustomName is not null).Select(line => line.Values.Id).ToHashSet();
        var materialKeys = original.SelectMany(line => line.Values.Materials.Select((material, index) => (line.Values.Id, index, material)))
            .Where(entry => entry.material.NomenclatureId is null).Select(entry => (entry.Id, entry.index)).ToHashSet();
        if (workIds.Count != workChoices.Count || !workIds.SetEquals(workChoices.Select(item => item.LineId))
            || workChoices.Any(item => item.WorkTypeId == Guid.Empty))
            throw new InvalidRequestException("Выберите вид работы для каждой строки со своим названием.");
        if (materialKeys.Count != materialChoices.Count || !materialKeys.SetEquals(materialChoices.Select(item => (item.LineId, item.MaterialIndex)))
            || materialChoices.Any(item => item.NomenclatureId == Guid.Empty))
            throw new InvalidRequestException("Выберите номенклатуру для каждого материала, введённого текстом.");
        var workByLine = workChoices.ToDictionary(item => item.LineId, item => item.WorkTypeId);
        var nomenclature = materialChoices.ToDictionary(item => (item.LineId, item.MaterialIndex), item => item.NomenclatureId);
        if (nomenclature.Count > 0)
        {
            var ids = nomenclature.Values.Distinct().ToArray();
            var found = await catalog.RefsAsync(FunctionalTag.RoleNomenclature, ids, ct) ?? [];
            if (found.Count(item => !item.Archived) != ids.Length)
                throw new InvalidRequestException("Выберите действующие позиции справочника номенклатуры.");
        }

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
            WorkTypeId = workByLine.GetValueOrDefault(l.Values.Id, l.Values.WorkTypeId),
            SectionId = sectionsByLine.TryGetValue(l.Values.Id, out var section) ? section.SectionId : l.Values.SectionId,
            Materials = l.Values.Materials.Select((material, index) => material.NomenclatureId is null
                ? material with { NomenclatureId = nomenclature[(l.Values.Id, index)] } : material).ToArray(),
            Photos = l.Values.Photos?.Select(p => p with { Id = finalPhotoOf[p.Id] }).ToArray(),
        }).ToArray();
        return new UnlistedTransfer([.. (target?.Lines ?? []).OrderBy(l => l.Position).Select(Copy), .. incoming], lineIds, photoIds,
            original.SelectMany(OriginalTexts).ToArray());
    }

    private static IEnumerable<string> OriginalTexts(UnlistedLine line, int index)
    {
        if (line.CustomName is { } name) yield return $"Строка {index + 1}, исходное название работы: «{name}».";
        foreach (var (material, position) in line.Values.Materials.Select((material, i) => (material, i + 1)))
            if (material.NomenclatureId is null && material.Note is { } text)
                yield return $"Строка {index + 1}, исходный текст материала {position}: «{text}».";
    }

    internal static ReportLineValues Copy(ReportLine line) => new(line.Id, line.WorkTypeId!.Value, line.VariantId, line.Volume!.Value,
        line.UnitId!.Value, line.SectionId, line.Location, line.Comment, line.IsCrew, line.Details,
        [.. line.Materials.OrderBy(m => m.Position).Select(m => new ReportMaterialValues(m.NomenclatureId, m.Note))],
        [.. line.Participants.Select(p => p.EmployeeId)], CrewRole: line.CrewRole);
}
