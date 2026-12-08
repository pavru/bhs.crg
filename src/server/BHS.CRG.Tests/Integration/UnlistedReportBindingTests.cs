using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Settings;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Review;
using BHS.CRG.Modules.Work.Unlisted;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed class UnlistedReportBindingTests(AssignmentHost host)
{
    private readonly WorkPeriodWorld _period = new(host);
    private ReportWorld World => _period.World;

    [Fact]
    public async Task Bound_edit_in_delivery_window_preserves_office_rows_and_does_not_enable_reads()
    {
        await World.SeedAsync();
        var site = World.SiteA;
        var employee = await World.EmployeeAsync("Монтажник");
        var (_, manager) = await World.ManagerAsync("Менеджер", site, WorkModule.DevicesManage);
        using var office = manager;
        using var phone = host.CreateClient();
        using var otherPhone = host.CreateClient();
        var revokedAt = DateTimeOffset.UtcNow;
        if (revokedAt <= Evening16) revokedAt = Evening16.ToUniversalTime().AddDays(1);
        var assignmentEnds = revokedAt.AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await World.Assignments.AssignedAsync(employee, site, AssignmentKind.Installer, "2026-10-01", assignmentEnds);
        var credentials = await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        await ConnectAsync(office, otherPhone, employee);
        var other = new FieldReportClient(otherPhone);

        var target = Guid.NewGuid();
        var source = Guid.NewGuid();
        var officeLine = Guid.NewGuid();
        var sourceLine = Guid.NewGuid();
        var officePhoto = Guid.NewGuid();
        var sourcePhoto = Guid.NewGuid();
        var existing = await SendAsync(client.CreateAsync(Report(target, officeLine, officePhoto, 6m, 40m, "day", site)),
            HttpStatusCode.Created);
        var targetSubmitted = await SendAsync(client.SubmitAsync(target, Version(existing), Guid.NewGuid(), Evening16), HttpStatusCode.OK);
        var draft = await SendAsync(client.CreateAsync(Report(source, sourceLine, sourcePhoto, 8m, 12m, "day")),
            HttpStatusCode.Created);
        var submitted = await SendAsync(client.SubmitAsync(source, Version(draft), Guid.NewGuid(), Evening16), HttpStatusCode.OK);
        var merged = await SendAsync(BindAsync(office, source, Version(submitted), new
        {
            constructionId = site, targetId = target, targetVersion = Version(targetSubmitted),
            hoursFrom = "target", changeId = Guid.NewGuid(),
        }), HttpStatusCode.OK);
        var mapped = Mapped(merged.GetProperty("binding"), "lines", sourceLine);
        var bound = await SendAsync(client.GetAsync(source), HttpStatusCode.OK);
        Assert.Equal(target, bound.GetProperty("binding").GetProperty("reportId").GetGuid());
        Assert.False(bound.TryGetProperty("lastReturn", out _));
        using var foreignSource = await other.GetAsync(source);
        Assert.Equal(HttpStatusCode.NotFound, foreignSource.StatusCode);

        host.ModuleTime = revokedAt;
        try { await RevokeAsync(office, credentials, "replacement"); }
        finally { host.ModuleTime = null; }
        await RefusedAsync(client.GetAsync(target), HttpStatusCode.Forbidden, "device-revoked");
        var oldAddress = await SendAsync(client.ChangeAsync(source, Version(submitted),
            Report(source, sourceLine, sourcePhoto, 8m, 13m, "day")), HttpStatusCode.Conflict);
        Assert.Equal("report-bound", oldAddress.GetProperty("reason").GetString());
        var version = Version(oldAddress.GetProperty("binding"));
        var secondPhoto = Guid.NewGuid();
        var edit = new
        {
            id = target, boundSourceId = source, constructionId = site, date = ReportWorld.Day16, shift = "day",
            hours = 8m, changeId = Guid.NewGuid(),
            lines = new[] { new { id = mapped, unitId = World.Unit, volume = 13m, photos = new[] { new { id = secondPhoto } } } },
        };
        await RefusedAsync(other.ChangeAsync(target, version, edit), HttpStatusCode.NotFound, "report-not-found");
        await RefusedAsync(client.ChangeAsync(target, Version(existing), edit), HttpStatusCode.Conflict, "version-conflict");
        await RefusedAsync(client.ChangeAsync(target, version, edit with
        {
            lines = [edit.lines[0] with { id = officeLine }],
        }), HttpStatusCode.BadRequest, "invalid-request");
        var result = await SendAsync(client.ChangeAsync(target, version, edit), HttpStatusCode.OK);
        Assert.False(result.TryGetProperty("lastReturn", out _));
        Assert.Equal(6m, result.GetProperty("hours").GetDecimal());
        var lines = result.GetProperty("lines");
        Assert.Equal(2, lines.GetArrayLength());
        Assert.Equal(officeLine, lines[0].GetProperty("id").GetGuid());
        Assert.Equal(40m, lines[0].GetProperty("volume").GetDecimal());
        Assert.Equal(officePhoto, lines[0].GetProperty("photos")[0].GetProperty("id").GetGuid());
        Assert.Equal(mapped, lines[1].GetProperty("id").GetGuid());
        Assert.Equal(13m, lines[1].GetProperty("volume").GetDecimal());
        Assert.Equal(new[] { sourcePhoto, secondPhoto }.Order(),
            lines[1].GetProperty("photos").EnumerateArray().Select(photo => photo.GetProperty("id").GetGuid()).Order());
        var replay = await SendAsync(client.ChangeAsync(target, version, edit), HttpStatusCode.OK);
        Assert.False(replay.TryGetProperty("lastReturn", out _));
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(result), Version(replay));
        Assert.Equal(1, await World.ReportCountAsync());
        await RefusedAsync(client.GetAsync(target), HttpStatusCode.Forbidden, "device-revoked");
    }

    [Fact]
    public async Task Concurrent_binding_reopens_accepted_night_and_maps_colliding_ids_once()
    {
        await World.SeedAsync();
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IAppSettingsStore>()
                .SetAsync(AppSettingKeys.CompanyTimeZone, "Asia/Vladivostok");
        var site = await World.Assignments.SiteAsync("Окленд", "Pacific/Auckland");
        var seed = new WorkTypeSeed(host);
        var nomenclature = await seed.TypeAsync(TestDirectories.NomenclatureCode, "Номенклатура");
        using (var scope = host.Services.CreateScope()) await TestDirectories.AssignRolesAsync(scope.ServiceProvider);
        var material = await seed.RecordAsync(nomenclature.Id, "Кабель");
        var archivedMaterial = await seed.RecordAsync(nomenclature.Id, "Архивный кабель");
        await seed.ArchiveAsync(archivedMaterial.Id);
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        var (_, firstManager) = await World.ManagerAsync("Первый менеджер", site, WorkModule.DevicesManage);
        var (_, secondManager) = await World.ManagerAsync("Второй менеджер", site);
        using var web = installer;
        using var office = firstManager;
        using var secondOffice = secondManager;
        using var phone = host.CreateClient();
        await World.Assignments.AssignedAsync(employee, site, AssignmentKind.Installer, "2026-10-01", "2026-11-16");
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        var targetId = Guid.NewGuid();
        var sharedLine = Guid.NewGuid();
        var sharedPhoto = Guid.NewGuid();
        var standard = await SendAsync(client.CreateAsync(Report(targetId, sharedLine, sharedPhoto, 6m, 40m, "night", site, materialId: material.Id)),
            HttpStatusCode.Created);
        var submitted = await SendAsync(client.SubmitAsync(targetId, Version(standard), Guid.NewGuid(), Evening16), HttpStatusCode.OK);
        var accepted = await SendAsync(AcceptAsync(office, targetId, Version(submitted)), HttpStatusCode.OK);
        Assert.Single((await FactsAsync(site)).Items);

        var sourceId = Guid.NewGuid();
        var customLine = Guid.NewGuid();
        var customPhoto = Guid.NewGuid();
        var draft = await SendAsync(client.CreateAsync(Report(sourceId, sharedLine, sharedPhoto, 8m, 12m, "night",
            custom: new { id = customLine, customName = "Обход трассы", unitId = World.Unit, volume = 2m,
                materials = new[] { new { note = "кабель из остатка" } }, photos = new[] { new { id = customPhoto } } })), HttpStatusCode.Created);
        var afterMidnight = new DateTimeOffset(2026, 11, 17, 2, 0, 0, TimeSpan.FromHours(10));
        var submitId = Guid.NewGuid();
        var source = await SendAsync(client.SubmitAsync(sourceId, Version(draft), submitId, afterMidnight), HttpStatusCode.OK);
        var cursor = source.GetProperty("seq").GetInt64();
        Assert.Equal(afterMidnight, source.GetProperty("submittedAt").GetDateTimeOffset());
        Assert.Single((await FactsAsync(site)).Items);

        var preview = await PreviewAsync(office, sourceId, site);
        Assert.True(preview.GetProperty("needsReacceptance").GetBoolean());
        Assert.True(preview.GetProperty("hoursDiffer").GetBoolean());
        Assert.Equal("Прокладка кабеля", preview.GetProperty("labels").GetProperty("workTypes").GetProperty(World.WorkType.ToString()).GetString());
        Assert.Equal("м", preview.GetProperty("labels").GetProperty("units").GetProperty(World.Unit.ToString()).GetString());
        Assert.Equal("Кабель", preview.GetProperty("labels").GetProperty("materials").GetProperty(material.Id.ToString()).GetString());
        Assert.Equal(8m, preview.GetProperty("source").GetProperty("hours").GetDecimal());
        Assert.Equal(6m, preview.GetProperty("target").GetProperty("hours").GetDecimal());
        Assert.Equal(Version(accepted), Version(preview.GetProperty("target")));
        var (_, outsideManager) = await World.ManagerAsync("Без целевой стройки", World.SiteA);
        using var outside = outsideManager;
        await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-16");
        await SendAsync(outside.GetAsync($"{UnlistedOfficeEndpoints.Path}/{sourceId}"), HttpStatusCode.OK);
        await SendAsync(outside.GetAsync($"{UnlistedOfficeEndpoints.Path}/{sourceId}/preview?constructionId={site}"), HttpStatusCode.NotFound);

        var body = new { constructionId = site, changeId = Guid.NewGuid(), targetId, targetVersion = Version(accepted), hoursFrom = "source",
            workTypes = new[] { new { lineId = customLine, workTypeId = World.WorkType } },
            materials = new[] { new { lineId = customLine, materialIndex = 0, nomenclatureId = material.Id } } };
        await SendAsync(BindAsync(outside, sourceId, Version(source), body), HttpStatusCode.NotFound);
        await SendAsync(BindAsync(office, sourceId, null, body), HttpStatusCode.BadRequest);
        await SendAsync(BindAsync(office, sourceId, Version(source), body with { targetVersion = Version(standard) }), HttpStatusCode.Conflict);
        await SendAsync(BindAsync(office, sourceId, Version(source), body with { workTypes = [] }), HttpStatusCode.BadRequest);
        await SendAsync(BindAsync(office, sourceId, Version(source), body with { materials = [] }), HttpStatusCode.BadRequest);
        await SendAsync(BindAsync(office, sourceId, Version(source), body with
        {
            materials = [new { lineId = customLine, materialIndex = 0, nomenclatureId = World.Unit }],
        }), HttpStatusCode.BadRequest);
        await SendAsync(BindAsync(office, sourceId, Version(source), body with
        {
            materials = [new { lineId = customLine, materialIndex = 0, nomenclatureId = archivedMaterial.Id }],
        }), HttpStatusCode.BadRequest);
        Assert.Equal(3, (await _period.Review.EntriesAsync(targetId)).Count);
        var otherBody = body with { changeId = Guid.NewGuid(), hoursFrom = "target" };
        var results = await Task.WhenAll(BindAsync(office, sourceId, Version(source), body), BindAsync(secondOffice, sourceId, Version(source), otherBody));
        using var winner = Assert.Single(results, result => result.StatusCode == HttpStatusCode.OK);
        using var loser = Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict);
        var merged = await ReadAsync(winner, HttpStatusCode.OK);
        Assert.Equal(targetId, merged.GetProperty("id").GetGuid());
        Assert.Equal("submitted", merged.GetProperty("status").GetString());
        Assert.Empty((await FactsAsync(site)).Items);
        var winningBody = ReferenceEquals(winner, results[0]) ? body : otherBody;
        var repeat = await SendAsync(BindAsync(office, sourceId, Version(source), winningBody), HttpStatusCode.OK);
        Assert.True(repeat.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(merged), Version(repeat));

        var binding = merged.GetProperty("binding");
        Assert.Equal(sourceId, binding.GetProperty("sourceId").GetGuid());
        var finalLine = Mapped(binding, "lines", sharedLine);
        var finalPhoto = Mapped(binding, "photos", sharedPhoto);
        Assert.NotEqual(sharedLine, finalLine);
        Assert.NotEqual(sharedPhoto, finalPhoto);
        var result = await SendAsync(client.GetAsync(targetId), HttpStatusCode.OK);
        Assert.Equal(ReportWorld.Day16, result.GetProperty("date").GetString());
        Assert.Equal("night", result.GetProperty("shift").GetString());
        Assert.Equal(winningBody.hoursFrom == "source" ? 8m : 6m, result.GetProperty("hours").GetDecimal());
        var finalCustom = Mapped(binding, "lines", customLine);
        Assert.Equal(new[] { sharedLine, finalLine, finalCustom }, result.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("id").GetGuid()));
        Assert.Equal(finalPhoto, result.GetProperty("lines")[1].GetProperty("photos")[0].GetProperty("id").GetGuid());
        var resolved = result.GetProperty("lines")[2];
        Assert.Equal(World.WorkType, resolved.GetProperty("workTypeId").GetGuid());
        Assert.Equal(World.Unit, resolved.GetProperty("unitId").GetGuid());
        Assert.Equal(2m, resolved.GetProperty("volume").GetDecimal());
        Assert.Equal(material.Id, resolved.GetProperty("materials")[0].GetProperty("nomenclatureId").GetGuid());
        Assert.Equal("кабель из остатка", resolved.GetProperty("materials")[0].GetProperty("note").GetString());
        Assert.Equal(Mapped(binding, "photos", customPhoto), resolved.GetProperty("photos")[0].GetProperty("id").GetGuid());
        var bound = await SendAsync(client.SubmitAsync(sourceId, Version(draft), submitId, afterMidnight), HttpStatusCode.OK);
        Assert.True(bound.GetProperty("replayed").GetBoolean());
        Assert.Equal(targetId, bound.GetProperty("id").GetGuid());
        Assert.Equal(Version(result), Version(bound));
        Assert.Equal(finalPhoto, Mapped(bound.GetProperty("binding"), "photos", sharedPhoto));
        var byOldId = await SendAsync(client.GetAsync(sourceId), HttpStatusCode.OK);
        Assert.Equal(targetId, byOldId.GetProperty("id").GetGuid());
        var needsRemap = await SendAsync(client.SubmitAsync(sourceId, Version(source), Guid.NewGuid()), HttpStatusCode.Conflict);
        Assert.Equal("report-bound", needsRemap.GetProperty("reason").GetString());
        Assert.Equal(targetId, needsRemap.GetProperty("binding").GetProperty("reportId").GetGuid());
        var firstPage = await client.FeedAsync(cursor, limit: 1);
        Assert.True(firstPage.GetProperty("more").GetBoolean());
        Assert.Equal(targetId, Assert.Single(firstPage.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var feed = await client.FeedAsync(firstPage.GetProperty("cursor").GetInt64(), limit: 1);
        var alias = Assert.Single(feed.GetProperty("items").EnumerateArray());
        Assert.Equal(sourceId, alias.GetProperty("id").GetGuid());
        Assert.Equal(targetId, alias.GetProperty("binding").GetProperty("reportId").GetGuid());
        Assert.Equal(Version(result), Version(alias.GetProperty("binding")));

        var journal = Assert.Single(await _period.Review.EntriesAsync(targetId), e => e.Kind == ReportJournalKinds.UnlistedBoundWithHoursConflict);
        Assert.Contains(sourceId.ToString(), journal.Comment);
        Assert.Contains(targetId.ToString(), journal.Comment);
        Assert.Contains("Прежний статус: accepted", journal.Comment);
        Assert.Contains("Обход трассы", journal.Comment);
        Assert.Contains("кабель из остатка", journal.Comment);
        var queue = await office.GetFromJsonAsync<JsonElement>(ReviewQueue.Path);
        Assert.Equal(1, queue.GetProperty("counts").GetProperty(ReviewMarks.HoursReview).GetInt32());
        const string returnComment = "Уточнить итог по привязанному отчёту";
        var returned = await SendAsync(ReturnAsync(office, targetId, Version(result), returnComment), HttpStatusCode.OK);
        var submittedAgain = await SendAsync(client.SubmitAsync(targetId, Version(returned), Guid.NewGuid(), Evening16),
            HttpStatusCode.OK);
        var target = await SendAsync(client.GetAsync(targetId), HttpStatusCode.OK);
        Assert.Equal(returnComment, target.GetProperty("lastReturn").GetProperty("comment").GetString());
        Assert.True(target.GetProperty("lastReturn").GetProperty("eventSeq").GetInt64() > 0);
        var sourceMap = await SendAsync(client.GetAsync(sourceId), HttpStatusCode.OK);
        Assert.False(sourceMap.TryGetProperty("lastReturn", out _));
        Assert.Equal(Version(target), Version(sourceMap.GetProperty("binding")));
        await SendAsync(AcceptAsync(office, targetId, Version(submittedAgain)), HttpStatusCode.OK);
        Assert.Equal(54m, (await FactsAsync(site)).Items.Sum(item => item.Volume));
    }

    [Fact]
    public async Task Hidden_draft_preview_hides_content_and_confirmation_makes_no_changes()
    {
        await World.SeedAsync();
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        var (_, manager) = await World.ManagerAsync("Менеджер", World.SiteA, WorkModule.DevicesManage);
        using var web = installer;
        using var office = manager;
        using var phone = host.CreateClient();
        await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-16");
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        var target = Guid.NewGuid();
        var targetDraft = await SendAsync(web.PostAsJsonAsync(ReportEndpoints.Path, World.Draft(target, World.SiteA)), HttpStatusCode.Created);
        var sourceId = Guid.NewGuid();
        var draft = await SendAsync(client.CreateAsync(Report(sourceId, Guid.NewGuid(), Guid.NewGuid(), 8m, 12m, "day")), HttpStatusCode.Created);
        var source = await SendAsync(client.SubmitAsync(sourceId, Version(draft), Guid.NewGuid(), Evening16), HttpStatusCode.OK);
        var preview = await PreviewAsync(office, sourceId, World.SiteA);
        Assert.True(preview.GetProperty("match").GetBoolean());
        Assert.True(preview.GetProperty("hiddenDraft").GetBoolean());
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("target").ValueKind);
        Assert.Equal(targetDraft.GetProperty("autoSubmitAt").GetDateTimeOffset(), preview.GetProperty("autoSubmitAt").GetDateTimeOffset());
        await SendAsync(BindAsync(office, sourceId, Version(source), new
        {
            constructionId = World.SiteA, changeId = Guid.NewGuid(),
        }), HttpStatusCode.Conflict);
        Assert.Single(await _period.Review.EntriesAsync(target));
        Assert.Equal(Version(source), Version(await SendAsync(client.GetAsync(sourceId), HttpStatusCode.OK)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("draft")]
    [InlineData("returned")]
    public async Task Binding_to_manual_submission_validates_resolved_work_type_before_writing(string? targetStatus)
    {
        await World.SeedAsync();
        var employee = await World.EmployeeAsync("Монтажник");
        var (_, manager) = await World.ManagerAsync("Менеджер", World.SiteA, WorkModule.DevicesManage);
        using var office = manager;
        using var phone = host.CreateClient();
        await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-16");
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        Guid? targetId = null;
        JsonElement? target = null;
        if (targetStatus is not null)
        {
            targetId = Guid.NewGuid();
            target = await SendAsync(office.PostAsJsonAsync(EntryReportEndpoints.Path,
                World.Draft(targetId.Value, World.SiteA, employee: employee)), HttpStatusCode.Created);
            if (targetStatus == "returned")
            {
                using var submit = AssignmentWorld.Versioned(HttpMethod.Post, $"{EntryReportEndpoints.Path}/{targetId}/submit",
                    Version(target.Value), new { deviceTime = Evening16 });
                var submitted = await SendAsync(office.SendAsync(submit), HttpStatusCode.OK);
                target = await SendAsync(ReturnAsync(office, targetId.Value, Version(submitted), "Уточните отчёт"), HttpStatusCode.OK);
            }
        }
        var journalCount = targetId is { } id ? (await _period.Review.EntriesAsync(id)).Count : 0;
        var sourceId = Guid.NewGuid();
        var unresolved = Guid.NewGuid();
        var draft = await SendAsync(client.CreateAsync(Report(sourceId, Guid.NewGuid(), Guid.NewGuid(), 8m, 12m, "day",
            custom: new { id = unresolved, customName = "Обход трассы", unitId = World.Unit, volume = 2m })), HttpStatusCode.Created);
        var source = await SendAsync(client.SubmitAsync(sourceId, Version(draft), Guid.NewGuid(), Evening16), HttpStatusCode.OK);
        var body = new { constructionId = World.SiteA, changeId = Guid.NewGuid(), targetId,
            targetVersion = target is { } found ? Version(found) : null,
            workTypes = new[] { new { lineId = unresolved, workTypeId = World.WorkTypeNeedsPlace } } };

        var rejected = await SendAsync(BindAsync(office, sourceId, Version(source), body), HttpStatusCode.UnprocessableEntity);
        var missing = Assert.Single(rejected.GetProperty("requiredMissing").EnumerateArray());
        Assert.Equal(unresolved, missing.GetProperty("lineId").GetGuid());
        Assert.Equal("location", missing.GetProperty("field").GetString());
        Assert.Equal(Version(source), Version(await SendAsync(client.GetAsync(sourceId), HttpStatusCode.OK)));
        if (targetId is { } existing)
        {
            Assert.Equal(journalCount, (await _period.Review.EntriesAsync(existing)).Count);
            Assert.Equal(Version(target!.Value), Version(await SendAsync(client.GetAsync(existing), HttpStatusCode.OK)));
        }
        else Assert.Equal(0, await World.ReportCountAsync());

        var confirmed = await SendAsync(BindAsync(office, sourceId, Version(source), body with
        {
            workTypes = [new { lineId = unresolved, workTypeId = World.WorkType }],
        }), HttpStatusCode.OK);
        Assert.Equal("submitted", confirmed.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Closed_target_refuses_a_fresh_source_version_and_open_target_creates_one_submitted_report()
    {
        await World.SeedAsync();
        var open = await World.Assignments.SiteAsync("Открытая стройка", "Asia/Vladivostok");
        var employee = await World.EmployeeAsync("Монтажник");
        var (managerId, manager) = await World.ManagerAsync("Менеджер", World.SiteA, WorkModule.DevicesManage);
        using var office = manager;
        using var phone = host.CreateClient();
        using var closer = await _period.CloserAsync();
        await World.Assignments.AssignedAsync(managerId, open, AssignmentKind.Manager, "2026-10-01", null);
        await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-16");
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        var id = Guid.NewGuid();
        var line = Guid.NewGuid();
        var photo = Guid.NewGuid();
        var draft = await SendAsync(client.CreateAsync(Report(id, line, photo, 8m, 12m, "day")), HttpStatusCode.Created);
        var source = await SendAsync(client.SubmitAsync(id, Version(draft), Guid.NewGuid(), Evening16), HttpStatusCode.OK);
        var firstPreview = await PreviewAsync(office, id, World.SiteA);
        Assert.False(firstPreview.GetProperty("periodClosed").GetBoolean());
        host.ClosureTime = Up19.ToUniversalTime();
        try { await WorkPeriodWorld.CloseAsync(closer, ReportWorld.Day16, World.SiteA, from: ReportWorld.Day16); }
        finally { host.ClosureTime = null; }

        var staleBody = new { constructionId = World.SiteA, changeId = Guid.NewGuid() };
        await SendAsync(BindAsync(office, id, Version(source), staleBody), HttpStatusCode.Conflict);
        Assert.True((await PreviewAsync(office, id, World.SiteA)).GetProperty("periodClosed").GetBoolean());
        Assert.Equal(0, await World.ReportCountAsync());
        Assert.Equal(Version(source), Version(await SendAsync(client.GetAsync(id), HttpStatusCode.OK)));

        var nextPreview = await PreviewAsync(office, id, open);
        Assert.False(nextPreview.GetProperty("periodClosed").GetBoolean());
        Assert.False(nextPreview.GetProperty("match").GetBoolean());
        var linked = await SendAsync(BindAsync(office, id, Version(source), staleBody with { constructionId = open }), HttpStatusCode.OK);
        var finalId = linked.GetProperty("id").GetGuid();
        Assert.Equal(line, Mapped(linked.GetProperty("binding"), "lines", line));
        Assert.Equal(photo, Mapped(linked.GetProperty("binding"), "photos", photo));
        var stored = (await World.ReportAsync(finalId))!;
        Assert.Equal(source.GetProperty("windowEndsAt").GetDateTimeOffset(), stored.WindowEndsAt);
        Assert.Equal(ReportShift.Day, stored.Shift);
        Assert.Equal(ReportStatus.Submitted, stored.Status);
        Assert.Equal(1, await World.ReportCountAsync());
        Assert.Empty((await FactsAsync(open)).Items);
    }

    private async Task<ActualWorksAnswer> FactsAsync(Guid site)
    {
        using var scope = host.Services.CreateScope();
        var contracts = scope.ServiceProvider.GetRequiredService<IModuleContracts>();
        var contract = Assert.IsType<ModuleContractAnswer<IActualWorks>.Connected>(contracts.Get<IActualWorks>()).Contract;
        var reader = ModuleReader.Of(Guid.NewGuid(), "Читатель факта", [WorkModule.FactsRead]);
        return Assert.IsType<ContractAnswer<ActualWorksAnswer>.Shown>(await contract.ReadAsync(reader, new(site))).Value;
    }

    private object Report(Guid id, Guid line, Guid photo, decimal hours, decimal volume, string shift, Guid? site = null,
        object? custom = null, Guid? materialId = null) => new
    {
        id, date = ReportWorld.Day16, shift, changeId = Guid.NewGuid(), hours, constructionId = site,
        unlistedSiteName = site is null ? "Подстанция" : null,
        lines = new object?[] { new { id = line, workTypeId = World.WorkType, unitId = World.Unit, volume,
            photos = new[] { new { id = photo } }, materials = materialId is { } material ? new[] { new { nomenclatureId = material } } : null },
            custom }.OfType<object>(),
    };

    private static Task<JsonElement> PreviewAsync(HttpClient office, Guid id, Guid site) =>
        SendAsync(office.GetAsync($"{UnlistedOfficeEndpoints.Path}/{id}/preview?constructionId={site}"), HttpStatusCode.OK);

    private static async Task<HttpResponseMessage> BindAsync(HttpClient office, Guid id, string? version, object body)
    {
        using var request = AssignmentWorld.Versioned(HttpMethod.Post, $"{UnlistedOfficeEndpoints.Path}/{id}/bind", version, body);
        return await office.SendAsync(request);
    }

    private static Guid Mapped(JsonElement binding, string key, Guid old) =>
        Assert.Single(binding.GetProperty(key).EnumerateArray(), item => item.GetProperty("sourceId").GetGuid() == old)
            .GetProperty("targetId").GetGuid();

    private static async Task<JsonElement> SendAsync(Task<HttpResponseMessage> request, HttpStatusCode status)
    {
        using var response = await request;
        return await ReadAsync(response, status);
    }
}
