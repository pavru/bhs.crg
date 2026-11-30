using System.Text.Json;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed record UnlistedLine(ReportLineValues Values, string? CustomName)
{
    internal object Body(int position, IReadOnlySet<Guid>? stored = null) => new
    {
        Values.Id, Position = position, WorkTypeId = Values.WorkTypeId == Guid.Empty ? (Guid?)null : Values.WorkTypeId,
        CustomName, Values.VariantId, Values.Volume, Values.UnitId, Values.SectionId, Values.Location, Values.Comment,
        Values.IsCrew, Values.Materials, Values.Participants, Values.CrewRole,
        Photos = (Values.Photos ?? []).Select(photo => new
        {
            photo.Id, photo.OriginalName, State = stored?.Contains(photo.Id) == true ? "stored" : "pending",
        }),
    };
}

internal static class UnlistedPayload
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static UnlistedLine[] Lines(UnlistedReport report) => JsonSerializer.Deserialize<UnlistedLine[]>(report.Lines, Json)!;

    internal static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    internal static UnlistedBinding Binding(UnlistedReport report) => JsonSerializer.Deserialize<UnlistedBinding>(report.Binding!, Json)!;

    internal static object BoundBody(UnlistedReport source, string sourceVersion, string targetVersion,
        bool fromFeed = false, bool replayed = false, string? reason = null)
    {
        var binding = Binding(source);
        return new
        {
            Id = fromFeed ? source.Id : binding.ReportId,
            Version = fromFeed ? sourceVersion : targetVersion,
            Status = "bound", source.Seq, Replayed = replayed, Reason = reason,
            Binding = new
            {
                binding.SourceId, binding.ReportId, binding.ConstructionId, Version = targetVersion, binding.Lines, binding.Photos,
            },
        };
    }

    internal static UnlistedLine[] Parse(ReportRequest body, UnlistedReport? existing)
    {
        var earlier = existing is null ? [] : Lines(existing);
        var priorPhotos = earlier.ToDictionary(line => line.Values.Id, line => line.Values.Photos);
        var lines = (body.Lines ?? []).Select((source, i) =>
        {
            var customName = source.Extra?.TryGetValue("customName", out var custom) == true && custom.ValueKind == JsonValueKind.String
                ? ReportRules.Text(custom.GetString()) : null;
            if (source.WorkTypeId == Guid.Empty || (source.WorkTypeId is null) == (customName is null))
                throw new InvalidRequestException($"Строка {i + 1}: укажите вид работы или своё название.");

            // Пустой внутренний идентификатор хранит строку без вида в непривязанной записи. Он не передаётся обычному Work.
            var line = ReportRequest.LineOf(source with { WorkTypeId = source.WorkTypeId ?? Guid.Empty, Details = null }, i);
            if (line.Id == Guid.Empty || line.UnitId == Guid.Empty || customName is not null && line.VariantId is not null)
                throw new InvalidRequestException($"Строка {i + 1}: проверьте идентификатор, единицу и вариант работы.");
            ReportRules.EnsureVolume(i, line.Volume);
            return new UnlistedLine(line with { Photos = line.Photos ?? priorPhotos.GetValueOrDefault(line.Id) }, customName);
        }).ToArray();
        if (lines.DistinctBy(line => line.Values.Id).Count() != lines.Length)
            throw new InvalidRequestException("Идентификатор строки указан дважды.");
        var photoIds = lines.SelectMany(line => line.Values.Photos ?? []).Select(photo => photo.Id).ToArray();
        if (photoIds.Distinct().Count() != photoIds.Length)
            throw new InvalidRequestException("Идентификатор фото указан на нескольких строках.");
        return lines;
    }

    internal static object Body(UnlistedReport report, string version, bool replayed = false, bool alreadySubmitted = false,
        IReadOnlySet<Guid>? stored = null) => new
    {
        report.Id, ConstructionId = (Guid?)null, UnlistedSiteName = report.SiteName, report.Date,
        Shift = Report.ShiftCode(report.Shift), report.Hours, report.Note, report.Seq, Version = version,
        Status = report.SubmittedAt is null ? "draft" : "submitted", report.CompanyTimeZoneId, report.WindowEndsAt,
        report.CreatedAt, report.UpdatedAt, report.SubmittedAt, Replayed = replayed, AlreadySubmitted = alreadySubmitted,
        Lines = Lines(report).Select((line, position) => line.Body(position, stored)).ToArray(),
    };
}
