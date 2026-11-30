using System.Globalization;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Crew;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Submission;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed class UnlistedBindingWriter(WorkDbContext db, UnlistedAccess access, UnlistedBindingPreview preview,
    ReportPeriods periods, ReportReads reads, ReportWriter writer, ReportPeople people, ReportJournal journal,
    CrewInputs crew, IModuleCatalog catalog, RequiredFields required, TimeProvider time)
{
    internal async Task<IResult> ConfirmAsync(ModuleReader reader, Guid id, UnlistedBindingRequest body, HttpRequest request,
        CancellationToken ct)
    {
        if (body.ChangeId == Guid.Empty) throw new InvalidRequestException("Укажите идентификатор подтверждения (changeId).");
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var boundaries = await periods.UnderWriteLockAsync(ct);
            var initial = await preview.SourceAsync(reader, id, ct, includeBound: true);
            _ = await preview.TargetAsync(reader, body.ConstructionId, ct);
            var related = await access.InstallerSitesAsync(initial, ct);
            foreach (var siteId in related.Append(body.ConstructionId).Distinct().Order())
                await db.LockSiteAsync(siteId, ct);
            await db.LockCrewShiftAsync(body.ConstructionId, initial.Date, initial.Shift, ct);
            await db.LockReportsAsync(initial.EmployeeId, ct);

            db.Entry(initial).State = EntityState.Detached;
            var source = await preview.SourceAsync(reader, id, ct, includeBound: true);
            var (viewer, site) = await preview.TargetAsync(reader, body.ConstructionId, ct);
            var seen = SeenVersions.Required(request, "отчёта без стройки");
            if (source.BoundReportId is { } bound)
            {
                var existing = UnlistedPayload.Binding(source);
                if (existing.ChangeId != body.ChangeId || existing.ConstructionId != site.Id)
                    throw new ReportVersionConflictException();
                var result = await reads.FindAsync(viewer, bound, ct) ?? throw new NotFoundException(ReportDesk.NotFoundText);
                return Reply(existing, result, replayed: true);
            }

            ReportPeriods.EnsureOpen(boundaries, site.Id, source.Date);
            if (seen != db.VersionOf(source)) throw new ReportVersionConflictException();
            var target = await preview.MatchingAsync(viewer, source, site.Id, ct);
            if (UnlistedBindingPreview.IsHidden(reader, viewer, target))
                throw new ConflictException("Совпал черновик. Дождитесь его подачи, чтобы привязать отчёт.");
            if (target?.Id != body.TargetId || (target is null ? null : db.VersionOf(target)) != body.TargetVersion)
                throw new ReportVersionConflictException();

            var transfer = await UnlistedBindingLines.ResolveAsync(reads, source, target, body, catalog, ct);
            var hoursConflict = target is not null && target.Hours != source.Hours;
            var headers = new ReportHeaderValues(site.Id, source.Date, source.Shift,
                SelectHours(source, target, hoursConflict, body.HoursFrom), target?.Note ?? source.Note);
            if (target is null || target.Status is ReportStatus.Draft or ReportStatus.Returned)
                await required.EnsureBindingSubmissionAsync(transfer.Lines, ct);
            var previous = target is null ? null : ReportJournal.Capture(target);
            var previousStatus = target is null ? null : Report.StatusCode(target.Status);
            var previousHours = target?.Hours;
            var now = time.GetUtcNow();
            var seq = await db.NextReportSeqAsync(source.EmployeeId, ct);
            var resultReport = await ApplyAsync(source, target, headers, transfer, seq, now, ct);
            await TransferPhotosAsync(source, resultReport, transfer, ct);
            var binding = new UnlistedBinding(source.Id, resultReport.Id, site.Id, body.ChangeId, transfer.LineIds, transfer.PhotoIds);
            var bindingSeq = await db.NextReportSeqAsync(source.EmployeeId, ct);
            source.Bind(resultReport.Id, UnlistedPayload.Serialize(binding), bindingSeq, now);
            db.Add(new UnlistedReportChange(bindingSeq, source.Id, body.ChangeId, "bound", null, now));
            var actor = await people.ActorAsync(viewer, ct);
            var executor = await people.ExecutorAsync(source.EmployeeId, ct);
            journal.Append(hoursConflict ? ReportJournalKinds.UnlistedBoundWithHoursConflict : ReportJournalKinds.UnlistedBound,
                resultReport, previous, actor, executor, body.ChangeId, seq, null, now,
                string.Join(" ", new[] { JournalNote(source, resultReport, previousStatus, previousHours, body.HoursFrom) }
                    .Concat(transfer.OriginalTexts)));
            await db.SaveChangesAsync(ct);
            db.Add(ReportChange.Of(seq, resultReport, body.ChangeId,
                target is null ? ReportChangeKind.Created : ReportChangeKind.Updated, null, now, db.VersionOf(resultReport)));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Reply(binding, resultReport, replayed: false);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ReportVersionConflictException();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new ReportVersionConflictException();
        }
    }

    private async Task TransferPhotosAsync(UnlistedReport source, Report target, UnlistedTransfer transfer,
        CancellationToken ct)
    {
        if (transfer.PhotoIds.Count == 0) return;
        var files = await access.FilesOf(source).ToListAsync(ct);
        var byPhotoId = files.ToDictionary(file => file.PhotoId);
        var targetPhotos = target.Lines.SelectMany(line => line.Photos).ToDictionary(photo => photo.Id);
        var instanceId = source.ScopeInstanceId ?? await db.DeviceSessions.AsNoTracking()
            .Where(device => device.Id == source.DeviceId).Select(device => device.InstanceId).SingleOrDefaultAsync(ct);
        foreach (var mapping in transfer.PhotoIds)
        {
            var photo = targetPhotos[mapping.TargetId];
            if (instanceId is { } instance)
                photo.DeclareInField(instance, source.ReportScopeId ?? source.DeviceId);
            if (byPhotoId.TryGetValue(mapping.SourceId, out var file)) photo.BindFile(file);
        }
        db.RemoveRange(files);
    }

    private async Task<Report> ApplyAsync(UnlistedReport source, Report? target, ReportHeaderValues header, UnlistedTransfer transfer,
        long seq, DateTimeOffset now, CancellationToken ct)
    {
        if (target is null)
        {
            var id = Guid.NewGuid();
            await db.LockReportCreationAsync(source.EmployeeId, id, ct);
            if (await UnlistedAccess.IdTakenAsync(db, id, ct) || await reads.HolderOfIdAsync(id, ct) is not null
                || await reads.DeletedHolderAsync(id, ct) is not null)
                throw new ReportVersionConflictException();
            var report = await writer.CreateAsync(id, source.EmployeeId, header, transfer.Lines, seq, now, ct,
                inheritedWindow: source.WindowEndsAt);
            report.Submit(source.SubmittedAt!.Value, ReportSubmitter.Manual, null, seq, now);
            await crew.SubmissionChangedAsync(report, ct);
            return report;
        }

        await writer.ChangeAsync(target, header, transfer.Lines, seq, now, ct);
        if (target.Status == ReportStatus.Accepted) target.ResubmitAcceptedEdit(now);
        else if (target.Status is ReportStatus.Draft or ReportStatus.Returned)
            target.Submit(source.SubmittedAt!.Value, ReportSubmitter.Manual, null, seq, now);
        await crew.SubmissionChangedAsync(target, ct);
        return target;
    }

    private static decimal? SelectHours(UnlistedReport source, Report? target, bool different, string? from)
    {
        if (!different) return source.Hours;
        return from switch
        {
            "source" => source.Hours,
            "target" when target?.Hours is { } value => value,
            _ => throw new InvalidRequestException("Укажите, какие часы сохранить (hoursFrom: source или target)."),
        };
    }

    private IResult Reply(UnlistedBinding binding, Report report, bool replayed) => Results.Ok(new
    {
        Binding = binding,
        Id = report.Id,
        Version = db.VersionOf(report),
        Status = Report.StatusCode(report.Status),
        Replayed = replayed,
    });

    private static string JournalNote(UnlistedReport source, Report target, string? previousStatus, decimal? previousHours, string? from)
    {
        static string Hours(decimal? hours) => hours?.ToString("0.##", CultureInfo.InvariantCulture) ?? "не указаны";
        var initial = $"Отчёт без стройки {source.Id} → отчёт {target.Id}. Исходные часы: {Hours(source.Hours)}.";
        if (previousStatus is null) return initial;
        var chosen = from == "source" ? "часы исходного отчёта" : from == "target" ? "часы совпавшего отчёта" : "совпавшие часы";
        return $"{initial} Прежний статус: {previousStatus}. Часы совпавшего отчёта: {Hours(previousHours)}. Выбраны {chosen} ({Hours(target.Hours)}).";
    }
}
