using System.Data;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed class FieldReportFeed(WorkDbContext db, ReportReads reads, ReportViews views, UnlistedAccess access)
{
    internal async Task<object> ListAsync(ReportViewer viewer, long since, int take, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await viewer.FieldDelivery!.CheckReadAsync(ct);
        var regular = await reads.SinceAsync(viewer, since, take, ct);
        var device = viewer.FieldDelivery.Access;
        var unlisted = await access.FeedAsync(device, since, take + 1, ct);
        var sourceIds = unlisted.Where(row => row.Report.BoundReportId is null).Select(row => row.Report.Id).ToArray();
        var storedByReport = await access.FeedPhotosAsync(device, sourceIds, ct);
        var boundIds = unlisted.Select(r => r.Report.BoundReportId).OfType<Guid>().Distinct().ToArray();
        var versions = boundIds.Length == 0 ? [] : await reads.VersionsOfAsync(viewer, boundIds, ct);

        var entries = regular.Items.Select(r => new Entry(
                Math.Max(r.Seq, r.Lines.SelectMany(l => l.Photos).Max(photo => photo.StoredSeq) ?? 0L), Report: r))
            .Concat(regular.Deleted.Select(r => new Entry(r.Seq, Gone: r)))
            .Concat(unlisted.Select(r =>
            {
                var v = UnlistedDelivery.Version(r.Version);
                if (r.Report.BoundReportId is not { } target)
                    return new Entry(r.Cursor, Body: UnlistedPayload.Body(r.Report, v, stored: storedByReport[r.Report.Id].ToHashSet()));
                return versions.TryGetValue(target, out var current)
                    ? new Entry(r.Report.Seq, Body: UnlistedPayload.BoundBody(r.Report, v, UnlistedDelivery.Version(current), fromFeed: true))
                    : new Entry(r.Report.Seq, Gone: new ReportGone(r.Report.Id, r.Report.Seq));
            }))
            .OrderBy(e => e.Seq).Take(take + 1).ToArray();
        var page = entries.Take(take).ToArray();
        var selected = page.Where(e => e.Report is not null).Select(e => e.Report!).ToArray();
        var bodies = (await views.ManyAsync(viewer, selected, ct, versions: regular.Versions)).ToDictionary(r => r.Id, FieldReportBody.Of);
        return new
        {
            Items = page.Where(e => e.Gone is null).Select(e => e.Report is { } r ? bodies[r.Id] : e.Body).ToArray(),
            Deleted = page.Where(e => e.Gone is not null).Select(e => e.Gone).ToArray(),
            Cursor = page.Length == 0 ? since : page[^1].Seq,
            More = regular.More || entries.Length > take,
            SupportsReturnHistory = true,
            SupportsReturnEventSeq = true,
        };
    }

    private sealed record Entry(long Seq, Report? Report = null, ReportGone? Gone = null, object? Body = null);
}
