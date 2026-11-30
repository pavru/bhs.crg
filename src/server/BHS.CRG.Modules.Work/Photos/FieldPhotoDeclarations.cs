using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;

namespace BHS.CRG.Modules.Work.Photos;

internal static class FieldPhotoDeclarations
{
    internal static HashSet<Guid> ExistingIds(FieldReportDelivery? delivery, Report report) =>
        delivery is null ? [] : report.Lines.SelectMany(line => line.Photos).Select(photo => photo.Id).ToHashSet();

    internal static void MarkNew(FieldReportDelivery? delivery, Report report, HashSet<Guid> existing)
    {
        if (delivery is null) return;
        foreach (var photo in report.Lines.SelectMany(line => line.Photos).Where(photo => !existing.Contains(photo.Id)))
            photo.DeclareInField(delivery.Access.InstanceId, delivery.Access.ReportScopeId);
    }
}
