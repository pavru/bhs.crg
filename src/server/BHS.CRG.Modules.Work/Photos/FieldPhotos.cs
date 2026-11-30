using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Unlisted;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Photos;

internal sealed class FieldPhotos(WorkDbContext db, ReportReads reads, ReportPeriods periods,
    LinePhotos photos, UnlistedAccess unlisted, TimeProvider time)
{
    internal async Task<IResult> ReceiveAsync(ReportViewer viewer, Guid reportId, Guid lineId, Guid photoId,
        Stream body, CancellationToken ct)
    {
        if (photoId == Guid.Empty) throw new InvalidRequestException("Идентификатор фото пуст.");
        var address = new Address(reportId, lineId, photoId);
        // Повтор и снятое объявление не читают файл. Перед записью проверяем допуск и карту заново.
        var (existing, _) = await CheckOrStoreAsync(viewer, address, files: null, ct);
        return existing ?? await photos.PrepareAndStoreAsync(photoId, body, async files =>
        {
            var (result, used) = await CheckOrStoreAsync(viewer, address, files, ct);
            return (result!, used);
        }, ct);
    }

    private async Task<(IResult? Result, bool Used)> CheckOrStoreAsync(ReportViewer viewer, Address address,
        PhotoFiles? files, CancellationToken ct)
    {
        var delivery = viewer.FieldDelivery!;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var boundaries = await periods.UnderWriteLockAsync(ct);
        await delivery.LockAsync(ct);
        var employeeId = delivery.Access.EmployeeId;
        await db.LockReportsAsync(employeeId, ct);
        var source = await UnlistedAccess.Own(db, delivery.Access).AsNoTracking()
            .SingleOrDefaultAsync(report => report.Id == address.ReportId, ct);
        if (source is not null)
        {
            delivery.EnsureDate(source.EmployeeId, source.Date);
            if (!UnlistedPayload.Lines(source).Any(line => line.Values.Id == address.LineId &&
                line.Values.Photos?.Any(photo => photo.Id == address.PhotoId) == true))
                return (Gone(), false);
            if (source.BoundReportId is null)
            {
                var stored = await unlisted.FilesOf(source).AsNoTracking().SingleOrDefaultAsync(file =>
                    file.LineId == address.LineId && file.PhotoId == address.PhotoId, ct);
                if (stored is not null) return (Reply(stored), false);
                if (files is null) return (null, false);
                stored = UnlistedPhotoFile.From(address.ReportId, address.LineId, address.PhotoId, files,
                    await db.NextReportSeqAsync(employeeId, ct), time.GetUtcNow());
                db.Add(stored);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return (Reply(stored), true);
            }
        }

        var target = source is null ? address : BoundAddress(source, address);
        var report = await reads.FindAsync(viewer, target.ReportId, ct) ?? throw new NotFoundException(ReportDesk.NotFoundText);
        delivery.EnsureDate(report.EmployeeId, report.Date);
        if (source is not null && (source.Date != report.Date || source.Shift != report.Shift ||
            UnlistedPayload.Binding(source).ConstructionId != report.ConstructionId))
            return (Gone(), false);
        var photo = report.Lines.FirstOrDefault(line => line.Id == target.LineId)?.Photos
            .FirstOrDefault(photo => photo.Id == target.PhotoId);
        if (photo is null) return (Gone(), false);
        if (source is null && (photo.FieldInstanceId != delivery.Access.InstanceId ||
            photo.FieldReportScopeId != delivery.Access.ReportScopeId))
            throw new NotFoundException(LinePhotos.NotFoundText);
        var closing = await photos.DeliveryClosingAsync(boundaries, report, photo, ct);
        if (photo.State == LinePhotoState.Stored) return (Results.Ok(LinePhotos.Dto(report.Id, photo)), false);
        if (files is null)
        {
            db.ChangeTracker.Clear();
            return (null, false);
        }
        photo.Store(files, await db.NextReportSeqAsync(employeeId, ct), time.GetUtcNow(), closing);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (Results.Ok(LinePhotos.Dto(report.Id, photo)), true);
    }

    private static Address BoundAddress(UnlistedReport source, Address address)
    {
        var binding = UnlistedPayload.Binding(source);
        return new Address(binding.ReportId, binding.Lines.Single(line => line.SourceId == address.LineId).TargetId,
            binding.Photos.Single(photo => photo.SourceId == address.PhotoId).TargetId);
    }

    private static IResult Reply(UnlistedPhotoFile file) => Results.Ok(new LinePhotoDto(file.PhotoId, file.ReportId,
        file.LineId, "stored", file.Size, file.Width, file.Height, file.StoredAt));

    private static IResult Gone() => FieldReportEndpoints.Refusal(410, "photo-removed");

    private sealed record Address(Guid ReportId, Guid LineId, Guid PhotoId);
}
