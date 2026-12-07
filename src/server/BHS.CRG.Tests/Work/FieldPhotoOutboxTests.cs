using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Unlisted;
using BHS.CRG.Tests.Generation;
using BHS.CRG.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Work;

[Collection(AssignmentHost.Collection)]
public sealed class FieldPhotoOutboxTests(AssignmentHost host)
{
    private readonly PhotoWorld _photos = new(host);
    private ReportWorld Reports => _photos.Reports;
    internal Func<HttpClient>? FieldClient { get; init; }

    private HttpClient Phone() => FieldClient?.Invoke() ?? host.CreateClient();

    [Fact]
    public async Task Outdated_upload_preserves_pending_photo_and_can_be_retried_by_a_supported_sender()
    {
        await _photos.SeedAsync();
        var employee = await Reports.EmployeeAsync("Монтажник");
        var (_, manager) = await Reports.ManagerAsync("Менеджер", Reports.SiteA,
            WorkModule.DevicesManage, WorkModule.SitesAll);
        using var office = manager;
        using var phone = Phone();
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        var (report, line, photo) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var draft = await BodyAsync(client.CreateAsync(Input(report, line, Reports.SiteA, photo)), HttpStatusCode.Created);
        var file = PhotoWorld.Shot();
        host.FieldSenderMinimum = 2;
        try
        {
            await RefusedAsync(UploadAsync(phone, report, line, photo, file, "1"), HttpStatusCode.Conflict, "client-outdated");
            await RefusedAsync(UploadAsync(phone, report, line, photo, file, null), HttpStatusCode.BadRequest, "invalid-request");
            await RefusedAsync(UploadAsync(phone, report, line, photo, file, "old"), HttpStatusCode.BadRequest, "invalid-request");
            Assert.Empty(await _photos.BlobsAsync());
            Assert.True(JsonElement.DeepEquals(draft, await BodyAsync(client.GetAsync(report))));
            var sent = await BodyAsync(UploadAsync(phone, report, line, photo, file, "2"));
            Assert.True(JsonElement.DeepEquals(sent, await BodyAsync(UploadAsync(phone, report, line, photo, file, "2"))));
            Assert.Single(await _photos.PhotosAsync());
        }
        finally
        {
            host.FieldSenderMinimum = WorkModule.MinimumFieldSenderVersionCode;
        }
    }

    [Fact]
    public async Task Office_accepts_text_and_only_the_declaring_scope_can_deliver_the_photo()
    {
        await _photos.SeedAsync();
        var employee = await Reports.EmployeeAsync("Монтажник");
        var (_, manager) = await Reports.ManagerAsync("Менеджер", Reports.SiteA,
            WorkModule.DevicesManage, WorkModule.SitesAll);
        using var office = manager;
        using var phone = Phone();
        using var otherPhone = Phone();
        await ConnectAsync(office, phone, employee);
        await ConnectAsync(office, otherPhone, employee);
        var client = new FieldReportClient(phone);
        var (report, line, photo, removed) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var limits = await phone.GetFromJsonAsync<JsonElement>($"{FieldReportClient.Path}/photo-limits");
        var count = limits.GetProperty("count").GetInt32();
        var tooMany = Enumerable.Range(0, count + 1).Select(_ => Guid.NewGuid()).ToArray();
        var rejected = await BodyAsync(client.CreateAsync(Input(report, line, Reports.SiteA, tooMany)), HttpStatusCode.BadRequest);
        Assert.Contains(limits.GetProperty("countText").GetString()!, rejected.GetProperty("error").GetString());
        var draft = await BodyAsync(client.CreateAsync(Input(report, line, Reports.SiteA, photo, removed)), HttpStatusCode.Created);
        var edited = await BodyAsync(client.ChangeAsync(report, Version(draft), Input(report, line, Reports.SiteA, photo)));
        await RefusedAsync(UploadAsync(phone, report, line, removed, PhotoWorld.Shot()), HttpStatusCode.Gone, "photo-removed");
        Assert.Empty(await _photos.BlobsAsync());
        await RefusedAsync(UploadAsync(otherPhone, report, line, photo, PhotoWorld.Shot()), HttpStatusCode.NotFound, "report-not-found");
        var submitted = await BodyAsync(client.SubmitAsync(report, Version(edited), Guid.NewGuid(), Evening16));
        var accepted = await BodyAsync(AcceptAsync(office, report, Version(submitted)));
        Assert.Equal("accepted", accepted.GetProperty("status").GetString());
        var tooBig = new byte[limits.GetProperty("maxBytes").GetInt32() + 1];
        using var refused = await UploadAsync(phone, report, line, photo, tooBig);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        Assert.Empty(await _photos.BlobsAsync());

        var sent = await BodyAsync(UploadAsync(phone, report, line, photo,
            PhotoSamples.WithExif(PhotoWorld.Shot(), PhotoSamples.Exif(6, PhotoSamples.Place))));
        var before = await SizeAsync();
        Assert.Equal(2, before.Count);
        var replay = await BodyAsync(UploadAsync(phone, report, line, photo, []));
        Assert.True(JsonElement.DeepEquals(sent, replay));
        Assert.Equal(before, await SizeAsync());
        var stored = Assert.Single(await _photos.PhotosAsync());
        Assert.Equal((600, 800), (stored.Width, stored.Height));
        Assert.Equal(PhotoSamples.Place.Lat, stored.GeoLat!.Value, 5);
        Assert.Equal(Version(accepted), Version(await BodyAsync(client.GetAsync(report))));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Unlisted_file_is_deduplicated_before_and_after_merge(bool deliverBeforeBind, bool raceWithBind)
    {
        await _photos.SeedAsync();
        var employee = await Reports.EmployeeAsync("Монтажник");
        await Reports.Assignments.AssignedAsync(employee, Reports.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        var (_, manager) = await Reports.ManagerAsync("Менеджер", Reports.SiteA, WorkModule.DevicesManage);
        var (_, outside) = await Reports.ManagerAsync("Другая стройка", Reports.SiteB);
        using var office = manager;
        using var stranger = outside;
        using var phone = Phone();
        await ConnectAsync(office, phone, employee);
        var field = new FieldReportClient(phone);
        var (source, line, photo, target) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var existing = await BodyAsync(field.CreateAsync(Input(target, Guid.NewGuid(), Reports.SiteA)), HttpStatusCode.Created);
        var targetBody = await BodyAsync(field.SubmitAsync(target, Version(existing), Guid.NewGuid(), Evening16));
        var draft = await BodyAsync(field.CreateAsync(Input(source, line, null, photo)), HttpStatusCode.Created);
        var file = PhotoWorld.Shot();
        var officeUrl = $"{UnlistedOfficeEndpoints.Path}/{source}/photos/{photo}";
        (int Count, long Bytes) before = default;
        if (deliverBeforeBind)
        {
            await BodyAsync(UploadAsync(phone, source, line, photo, file));
            before = await SizeAsync();
            Assert.Equal(2, before.Count);
            using var hidden = await office.GetAsync(officeUrl);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            var afterPhoto = await BodyAsync(field.GetAsync(source));
            Assert.Equal(Version(draft), Version(afterPhoto));
            Assert.Equal("stored", afterPhoto.GetProperty("lines")[0].GetProperty("photos")[0].GetProperty("state").GetString());
        }
        var submitted = await BodyAsync(field.SubmitAsync(source, Version(draft), Guid.NewGuid(), Evening16));
        if (deliverBeforeBind)
        {
            Assert.NotEmpty(await office.GetByteArrayAsync(officeUrl));
            Assert.NotEmpty(await office.GetByteArrayAsync(officeUrl + "/preview"));
            using var outsideScope = await stranger.GetAsync(officeUrl);
            Assert.Equal(HttpStatusCode.NotFound, outsideScope.StatusCode);
        }
        using var bind = AssignmentWorld.Versioned(HttpMethod.Post, $"{UnlistedOfficeEndpoints.Path}/{source}/bind",
            Version(submitted), new { constructionId = Reports.SiteA, targetId = target, targetVersion = Version(targetBody), changeId = Guid.NewGuid() });
        var racingUpload = raceWithBind ? BodyAsync(UploadAsync(phone, source, line, photo, file)) : null;
        var bound = await BodyAsync(office.SendAsync(bind));
        if (racingUpload is not null) await racingUpload;
        var result = await BodyAsync(UploadAsync(phone, source, line, photo, file));
        Assert.Equal(target, result.GetProperty("reportId").GetGuid());
        Assert.True(JsonElement.DeepEquals(result, await BodyAsync(UploadAsync(phone, source, line, photo, []))));
        Assert.Equal(Version(bound), Version(await BodyAsync(field.GetAsync(target))));
        Assert.Single(await _photos.PhotosAsync());
        Assert.Equal(2, (await SizeAsync()).Count);
        if (deliverBeforeBind) Assert.Equal(before, await SizeAsync());
        await VerifyRestoreAsync(office, $"/api/work/photos/{result.GetProperty("id").GetGuid()}", unlisted: false);
    }

    [Fact]
    public async Task Backup_restores_unlisted_original_and_preview_before_binding()
    {
        await _photos.SeedAsync();
        var employee = await Reports.EmployeeAsync("Монтажник");
        var (_, manager) = await Reports.Assignments.UserAsync("Администратор", WorkModule.DevicesManage,
            WorkModule.SitesAll, WorkModule.UnlistedRead);
        using var office = manager;
        using var phone = Phone();
        await ConnectAsync(office, phone, employee);
        var field = new FieldReportClient(phone);
        var (source, line, photo) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var draft = await BodyAsync(field.CreateAsync(Input(source, line, null, photo)), HttpStatusCode.Created);
        await BodyAsync(field.SubmitAsync(source, Version(draft), Guid.NewGuid(), Evening16));
        await BodyAsync(UploadAsync(phone, source, line, photo, PhotoWorld.Shot()));
        await VerifyRestoreAsync(office, $"{UnlistedOfficeEndpoints.Path}/{source}/photos/{photo}", unlisted: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_can_deliver_only_photos_from_its_transferred_scope(bool expired)
    {
        await _photos.SeedAsync();
        var employee = await Reports.EmployeeAsync("Монтажник");
        var (_, manager) = await Reports.Assignments.UserAsync("Администратор", WorkModule.DevicesManage, WorkModule.SitesAll);
        using var office = manager;
        using var phone = Phone();
        using var unrelated = Phone();
        using var replacement = Phone();
        var initial = await ConnectAsync(office, phone, employee);
        var active = await RotateAsync(phone, initial);
        await ConnectAsync(office, unrelated, employee);
        var (report, line, photo, otherReport, otherLine, otherPhoto) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await BodyAsync(new FieldReportClient(phone).CreateAsync(Input(report, line, Reports.SiteA, photo)), HttpStatusCode.Created);
        await BodyAsync(new FieldReportClient(unrelated).CreateAsync(Input(otherReport, otherLine, null, otherPhoto)), HttpStatusCode.Created);
        if (expired)
        {
            using var scope = host.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<WorkDbContext>().DeviceSessions.Where(s => s.Id == initial.DeviceId)
                .ExecuteUpdateAsync(update => update.SetProperty(s => s.SessionExpiresAt, AssignmentHost.Now.AddMinutes(-1)));
        }
        else await RevokeAsync(office, initial, "lost");
        var devices = await office.GetFromJsonAsync<JsonElement>($"/api/work/devices/employees/{employee}");
        var row = Assert.Single(devices.EnumerateArray(), item => item.GetProperty("deviceId").GetGuid() == initial.DeviceId);
        var invited = await BodyAsync(FieldDeviceSessionTests.ReplaceAsync(office, initial.DeviceId, Version(row), Guid.NewGuid()));
        var joined = await BodyAsync(replacement.PostAsJsonAsync("/api/field/join",
            new { invitationCode = invited.GetProperty("invitationCode").GetString() }));
        var credentials = joined.Deserialize<DeviceCredentials>(JsonSerializerOptions.Web)!;
        replacement.DefaultRequestHeaders.Authorization = new("Bearer", credentials.AccessToken);
        await RefusedAsync(UploadAsync(phone, report, line, photo, PhotoWorld.Shot()), HttpStatusCode.Forbidden, "device-revoked");
        foreach (var refresh in new[] { initial.RefreshToken, active.RefreshToken })
            await RefusedAsync(RefreshAsync(phone, refresh), HttpStatusCode.Forbidden, "device-revoked");
        await RefusedAsync(UploadAsync(replacement, otherReport, otherLine, otherPhoto, PhotoWorld.Shot()),
            HttpStatusCode.NotFound, "report-not-found");
        await BodyAsync(UploadAsync(replacement, report, line, photo, PhotoWorld.Shot()));
        Assert.Single(await _photos.PhotosAsync());
    }

    private object Input(Guid report, Guid line, Guid? site, params Guid[] photos) => new
    {
        id = report, constructionId = site, unlistedSiteName = site is null ? "Новый объект" : null,
        date = ReportWorld.Day16, shift = "day", hours = 8, changeId = Guid.NewGuid(),
        lines = new[] { _photos.Line(line, photos) },
    };

    private async Task<(int Count, long Bytes)> SizeAsync()
    {
        using var scope = host.Services.CreateScope();
        var estimate = await scope.ServiceProvider.GetRequiredService<BackupService>().EstimateSizeAsync(long.MaxValue, BackupScope.Full);
        var work = Assert.Single(estimate.Variant.Modules, module => module.Code == WorkModule.ModuleCode);
        return (work.Count, work.Bytes);
    }

    private async Task VerifyRestoreAsync(HttpClient office, string originalUrl, bool unlisted)
    {
        var previewUrl = originalUrl + "/preview";
        var original = await office.GetByteArrayAsync(originalUrl);
        var preview = await office.GetByteArrayAsync(previewUrl);
        var size = await SizeAsync();
        var paths = await _photos.BlobsAsync();
        Assert.Equal(2, paths.Count);
        using var export = host.Services.CreateScope();
        var (archive, _) = await export.ServiceProvider.GetRequiredService<BackupService>().ExportAsync(BackupScope.Full);
        await using var zip = archive;
        await using var copy = new MemoryStream();
        await zip.CopyToAsync(copy);
        copy.Position = 0;
        using (var drop = host.Services.CreateScope())
        {
            var db = drop.ServiceProvider.GetRequiredService<WorkDbContext>();
            if (unlisted) await db.Set<UnlistedPhotoFile>().ExecuteDeleteAsync();
            else await db.Set<LinePhoto>().ExecuteDeleteAsync();
            foreach (var path in paths)
                await drop.ServiceProvider.GetRequiredService<IBlobStorage>().DeleteAsync(path, WorkModule.ModuleCode);
        }
        using (var missing = await office.GetAsync(originalUrl)) Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var import = host.Services.CreateScope();
        var restored = await import.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(copy);
        Assert.True(restored.Success, string.Join("; ", restored.Warnings));
        Assert.Equal(original, await office.GetByteArrayAsync(originalUrl));
        Assert.Equal(preview, await office.GetByteArrayAsync(previewUrl));
        Assert.Equal(size, await SizeAsync());
    }

    internal static async Task<HttpResponseMessage> UploadAsync(HttpClient phone, Guid report, Guid line, Guid photo,
        byte[] file, string? versionCode = "1")
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{FieldReportClient.Path}/{report}/lines/{line}/photos/{photo}")
        {
            Content = new ByteArrayContent(file),
        };
        if (versionCode is not null) request.Headers.Add("X-Field-Version-Code", versionCode);
        request.Content.Headers.ContentType = new("image/jpeg");
        return await phone.SendAsync(request);
    }

    private static async Task<JsonElement> BodyAsync(Task<HttpResponseMessage> operation, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var result = await operation;
        return await ReadAsync(result, status);
    }
}
