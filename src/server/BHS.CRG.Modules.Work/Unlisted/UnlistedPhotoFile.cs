using BHS.CRG.Modules.Data;
using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed record UnlistedPhotoFile(
    Guid ReportId, Guid LineId, Guid PhotoId, string BlobPath, string PreviewBlobPath,
    long Size, int Width, int Height, double? GeoLat, double? GeoLon, double? GeoAlt,
    DateTimeOffset? TakenAt, DateTimeOffset StoredAt, long StoredSeq) : IIsolatedRecord
{
    internal static UnlistedPhotoFile From(Guid reportId, Guid lineId, Guid photoId, PhotoFiles files,
        long seq, DateTimeOffset now) => new(reportId, lineId, photoId, files.BlobPath, files.PreviewBlobPath,
        files.Prepared.Image.LongLength, files.Prepared.Width, files.Prepared.Height,
        files.Prepared.Geo?.Lat, files.Prepared.Geo?.Lon, files.Prepared.Geo?.Alt,
        files.Prepared.TakenAt?.ToUniversalTime(), LinePhoto.Stamp(now), seq);

    internal static void Configure(ModelBuilder builder)
    {
        var file = builder.Entity<UnlistedPhotoFile>();
        file.ToTable("unlisted_photo_files");
        file.HasKey(f => new { f.ReportId, f.LineId, f.PhotoId });
        file.HasOne<UnlistedReport>().WithMany().HasForeignKey(f => f.ReportId);
        file.Property(f => f.ReportId).HasColumnName("report_id");
        file.Property(f => f.LineId).HasColumnName("line_id");
        file.Property(f => f.PhotoId).HasColumnName("photo_id");
        file.Property(f => f.BlobPath).HasColumnName("blob_path");
        file.Property(f => f.PreviewBlobPath).HasColumnName("preview_blob_path");
        file.Property(f => f.Size).HasColumnName("size");
        file.Property(f => f.Width).HasColumnName("width");
        file.Property(f => f.Height).HasColumnName("height");
        file.Property(f => f.GeoLat).HasColumnName("geo_lat");
        file.Property(f => f.GeoLon).HasColumnName("geo_lon");
        file.Property(f => f.GeoAlt).HasColumnName("geo_alt");
        file.Property(f => f.TakenAt).HasColumnName("taken_at");
        file.Property(f => f.StoredAt).HasColumnName("stored_at");
        file.Property(f => f.StoredSeq).HasColumnName("stored_seq");
    }
}
