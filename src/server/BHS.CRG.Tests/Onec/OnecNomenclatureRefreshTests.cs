using System.Net;
using System.Text;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Jobs;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Common;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Onec;

public sealed class OnecNomenclatureRefreshTests(OnecNomenclatureRefreshHost fixture)
    : IClassFixture<OnecNomenclatureRefreshHost>, IAsyncLifetime
{
    private static readonly CancellationToken TestToken = CancellationToken.None;
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private readonly JobQueue _queue = new();
    private readonly Guid _sourceId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private OnecSourceResolver _resolver = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        _resolver = new OnecSourceResolver(new OnecODataOptions
        {
            SourceId = _sourceId, BaseUrl = "https://onec.example.invalid/odata/standard.odata/",
            AllowedAddresses = ["192.0.2.1"], Username = "synthetic", Password = "synthetic",
        });
        using var scope = fixture.Services.CreateScope();
        var db = Db(scope);
        var connection = _resolver.Resolve(_sourceId, OnecSourceResolver.UnfProfile);
        var setting = await db.OnecSettings.SingleAsync();
        setting.SourceId = _sourceId;
        setting.Profile = connection.Profile;
        setting.Fingerprint = connection.Fingerprint;
        setting.Version = Guid.NewGuid();
        setting.Enabled = true;
        db.OnecSources.Add(new OnecSource { Id = _sourceId, Profile = connection.Profile });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        using var scope = fixture.Services.CreateScope();
        var db = Db(scope);
        await db.OnecSettings.ExecuteUpdateAsync(setters => setters
            .SetProperty(s => s.Enabled, false).SetProperty(s => s.SourceId, (Guid?)null)
            .SetProperty(s => s.Profile, (string?)null).SetProperty(s => s.Fingerprint, (string?)null));
    }

    [Fact]
    public async Task Concurrent_operators_share_attempt_and_recovery_cannot_interrupt_live_owner()
    {
        var requests = await Task.WhenAll(EnqueueAsync(_userId), EnqueueAsync(Guid.NewGuid()));
        Assert.Equal(requests[0], requests[1]);
        var jobId = (await LoadAttemptAsync(requests[0])).JobId!.Value;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var remote = new SyntheticSource(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$metadata", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(ct);
            }
            return SyntheticSource.EmptyOrMetadata(request);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunAsync(jobId, remote, deadline.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            await RecoverAsync();
            await RunAsync(jobId, remote, deadline.Token);
            Assert.Equal(OnecAttemptStatus.Running, (await LoadAttemptAsync(requests[0])).Status);
        }
        finally
        {
            resume.TrySetResult();
            await running;
        }

        Assert.Equal(OnecAttemptStatus.Succeeded, (await LoadAttemptAsync(requests[0])).Status);
        using var scope = fixture.Services.CreateScope();
        var db = Db(scope);
        Assert.NotNull(await CurrentGenerationAsync(db));
        Assert.Equal(1, await db.OnecGenerations.CountAsync(g => g.SourceId == _sourceId));
        Assert.Equal(JobStatus.Succeeded, (await db.Jobs.SingleAsync(j => j.Id == jobId)).Status);
        Assert.Equal(8, remote.Reads);
    }

    [Fact]
    public async Task Failed_source_and_changed_setting_preserve_previous_generation_then_repeat_succeeds()
    {
        using var healthy = new SyntheticSource((request, _) =>
        {
            var uri = request.RequestUri!;
            var firstNomenclaturePage = Uri.UnescapeDataString(uri.AbsolutePath)
                .EndsWith("Catalog_Номенклатура", StringComparison.Ordinal)
                && QueryHelpers.ParseQuery(uri.Query)["$skip"] == "0";
            return Task.FromResult(firstNomenclaturePage && !QueryHelpers.ParseQuery(uri.Query).ContainsKey("$filter")
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"value":[{
                          "Ref_Key":"77777777-1111-4111-8111-111111111111",
                          "Description":"Synthetic snapshot","Code":null,"Артикул":"",
                          "IsFolder":false,"DeletionMark":false,"DataVersion":"SYNTHETIC",
                          "Parent_Key":null,"ЕдиницаИзмерения_Key":null,"КатегорияНоменклатуры_Key":null,"ТипНоменклатуры":"Запас"
                        }]}
                        """, Encoding.UTF8, "application/json"),
                }
                : SyntheticSource.EmptyOrMetadata(request));
        });
        var success = await EnqueueAsync(_userId);
        await RunAsync((await LoadAttemptAsync(success)).JobId!.Value, healthy);
        using var query = fixture.Services.CreateScope();
        var previous = await CurrentGenerationAsync(Db(query));
        Assert.NotNull(previous);
        var originalNode = await Db(query).OnecNodes.AsNoTracking().SingleAsync(n => n.GenerationId == previous);
        Assert.Equal("Synthetic snapshot", originalNode.Description);

        var failed = await EnqueueAsync(_userId);
        using var broken = new SyntheticSource((request, _) => Task.FromResult(
            Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).EndsWith("Catalog_КатегорииНоменклатуры",
                StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : SyntheticSource.EmptyOrMetadata(request)));
        await RunAsync((await LoadAttemptAsync(failed)).JobId!.Value, broken);
        Assert.Equal(OnecAttemptStatus.Failed, (await LoadAttemptAsync(failed)).Status);
        Assert.Equal(previous, await CurrentGenerationAsync(Db(query)));

        var changed = await EnqueueAsync(_userId);
        using var modified = new SyntheticSource(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$metadata", StringComparison.Ordinal))
            {
                using var scope = fixture.Services.CreateScope();
                await Db(scope).OnecSettings.ExecuteUpdateAsync(
                    setters => setters.SetProperty(s => s.Version, Guid.NewGuid()), ct);
            }
            return SyntheticSource.EmptyOrMetadata(request);
        });
        await RunAsync((await LoadAttemptAsync(changed)).JobId!.Value, modified);
        Assert.Equal("settings-changed", (await LoadAttemptAsync(changed)).ErrorCode);
        Assert.Equal(previous, await CurrentGenerationAsync(Db(query)));

        var repeat = await EnqueueAsync(_userId);
        await RunAsync((await LoadAttemptAsync(repeat)).JobId!.Value, healthy);
        Assert.Equal(OnecAttemptStatus.Succeeded, (await LoadAttemptAsync(repeat)).Status);
        var current = await CurrentGenerationAsync(Db(query));
        Assert.NotEqual(previous, current);
        var newNode = await Db(query).OnecNodes.AsNoTracking().SingleAsync(n => n.GenerationId == current);
        Assert.Equal(originalNode.RefKey, newNode.RefKey);
    }

    [Fact]
    public async Task Interrupted_project_pages_keep_previous_project_generation_and_publish_units()
    {
        const OnecSnapshotScope scope = OnecSnapshotScope.Projects | OnecSnapshotScope.Units;
        using var healthy = new SyntheticSource();
        var initial = await EnqueueAsync(_userId, scope);
        await RunAsync((await LoadAttemptAsync(initial)).JobId!.Value, healthy, scope: scope);
        Assert.Equal(OnecAttemptStatus.Succeeded, (await LoadAttemptAsync(initial)).Status);
        using var query = fixture.Services.CreateScope();
        var db = Db(query);
        var previous = await db.OnecSources.AsNoTracking().SingleAsync(s => s.Id == _sourceId);
        Assert.NotNull(previous.ProjectsGenerationId);
        Assert.NotNull(previous.UnitsGenerationId);

        using var interrupted = new SyntheticSource((request, _) =>
        {
            var uri = request.RequestUri!;
            var parameters = QueryHelpers.ParseQuery(uri.Query);
            if (Uri.UnescapeDataString(uri.AbsolutePath).EndsWith("Catalog_Проекты", StringComparison.Ordinal)
                && parameters["$top"] == "50")
                return Task.FromResult(parameters["$skip"] == "0"
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                            {"value":[{"Ref_Key":"77777777-1111-4111-8111-111111111111",
                              "Code":null,"Description":"Synthetic project","DeletionMark":false,"Parent_Key":null}]}
                            """, Encoding.UTF8, "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.Forbidden));
            return Task.FromResult(SyntheticSource.EmptyOrMetadata(request));
        });
        var changed = await EnqueueAsync(_userId, scope);
        await RunAsync((await LoadAttemptAsync(changed)).JobId!.Value, interrupted, scope: scope);
        var result = await LoadAttemptAsync(changed);
        Assert.Equal(OnecAttemptStatus.Failed, result.Status);
        Assert.Equal("source-access-denied", result.ProjectsError);
        Assert.Equal(0, result.UnitCount);
        var current = await db.OnecSources.AsNoTracking().SingleAsync(s => s.Id == _sourceId);
        Assert.Equal(previous.ProjectsGenerationId, current.ProjectsGenerationId);
        Assert.NotEqual(previous.UnitsGenerationId, current.UnitsGenerationId);
        await RecoverAsync();
        Assert.True(await db.OnecGenerations.AnyAsync(g => g.Id == current.ProjectsGenerationId));
        Assert.True(await db.OnecGenerations.AnyAsync(g => g.Id == current.UnitsGenerationId));

        var late = await EnqueueAsync(_userId, scope);
        var replacement = Guid.NewGuid();
        using var switched = new SyntheticSource(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            var parameters = QueryHelpers.ParseQuery(uri.Query);
            if (Uri.UnescapeDataString(uri.AbsolutePath).EndsWith("Catalog_Проекты", StringComparison.Ordinal)
                && parameters["$top"] == "50")
            {
                using var change = fixture.Services.CreateScope();
                var store = Db(change);
                store.OnecSources.Add(new OnecSource { Id = replacement, Profile = OnecSourceResolver.UnfProfile });
                await store.SaveChangesAsync(ct);
                await store.OnecSettings.ExecuteUpdateAsync(update => update
                    .SetProperty(s => s.SourceId, replacement)
                    .SetProperty(s => s.Version, Guid.NewGuid()), ct);
            }
            return SyntheticSource.EmptyOrMetadata(request);
        });
        await RunAsync((await LoadAttemptAsync(late)).JobId!.Value, switched, scope: scope);
        Assert.Equal("settings-changed", (await LoadAttemptAsync(late)).ErrorCode);
        var afterSwitch = await db.OnecSources.AsNoTracking().SingleAsync(s => s.Id == _sourceId);
        Assert.Equal(current.ProjectsGenerationId, afterSwitch.ProjectsGenerationId);
        Assert.Equal(current.UnitsGenerationId, afterSwitch.UnitsGenerationId);
        Assert.False(await db.OnecGenerations.AnyAsync(g => g.SourceId == replacement));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Partial_permission_revocation_preserves_other_project_publication(bool beforeReading)
    {
        const OnecSnapshotScope requested = OnecSnapshotScope.Projects | OnecSnapshotScope.Units;
        using var healthy = new SyntheticSource();
        var first = await EnqueueAsync(_userId, requested);
        await RunAsync((await LoadAttemptAsync(first)).JobId!.Value, healthy, scope: requested);
        using var query = fixture.Services.CreateScope();
        var db = Db(query);
        var previous = await db.OnecSources.AsNoTracking().SingleAsync(s => s.Id == _sourceId);
        Assert.NotNull(previous.ProjectsGenerationId);
        Assert.NotNull(previous.UnitsGenerationId);

        var allowed = beforeReading ? OnecSnapshotScope.Projects : requested;
        var unitRequests = 0;
        using var remote = new SyntheticSource((request, _) =>
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (path.EndsWith("Catalog_КлассификаторЕдиницИзмерения", StringComparison.Ordinal))
                unitRequests++;
            if (path.EndsWith("Catalog_Проекты", StringComparison.Ordinal))
                allowed = OnecSnapshotScope.Projects;
            return Task.FromResult(SyntheticSource.EmptyOrMetadata(request));
        });
        var second = await EnqueueAsync(_userId, requested);
        await RunAsync((await LoadAttemptAsync(second)).JobId!.Value, remote, permissions: () => allowed);

        var attempt = await LoadAttemptAsync(second);
        Assert.Equal(OnecAttemptStatus.Failed, attempt.Status);
        Assert.Equal("access-revoked", attempt.ErrorCode);
        Assert.Equal(requested, attempt.Scope);
        Assert.Equal(OnecSnapshotScope.Units, attempt.RevokedScope);
        Assert.Equal(0, attempt.ProjectCount);
        Assert.Null(attempt.UnitCount);
        Assert.Equal(!beforeReading, unitRequests > 0);
        var current = await db.OnecSources.AsNoTracking().SingleAsync(s => s.Id == _sourceId);
        Assert.NotEqual(previous.ProjectsGenerationId, current.ProjectsGenerationId);
        Assert.Equal(previous.UnitsGenerationId, current.UnitsGenerationId);
    }

    [Fact]
    public async Task Running_attempt_can_only_be_shared_for_directions_still_being_read()
    {
        const OnecSnapshotScope requested = OnecSnapshotScope.Stock | OnecSnapshotScope.Projects;
        var first = await EnqueueAsync(_userId, requested);
        var jobId = (await LoadAttemptAsync(first)).JobId!.Value;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var remote = new SyntheticSource(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$metadata", StringComparison.Ordinal))
            {
                reading.TrySetResult();
                await resume.Task.WaitAsync(ct);
            }
            return SyntheticSource.EmptyOrMetadata(request);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunAsync(jobId, remote, deadline.Token, scope: OnecSnapshotScope.Projects);
        var otherOperator = Guid.NewGuid();
        try
        {
            await reading.Task.WaitAsync(deadline.Token);
            var current = await LoadAttemptAsync(first);
            Assert.Equal(OnecAttemptStatus.Running, current.Status);
            Assert.Equal(OnecSnapshotScope.Stock, current.RevokedScope);
            var conflict = await Assert.ThrowsAsync<OnecODataException>(() => EnqueueAsync(otherOperator));
            Assert.Equal("refresh-in-progress", conflict.Code);
            Assert.Equal(first, await EnqueueAsync(otherOperator, OnecSnapshotScope.Projects));
        }
        finally
        {
            resume.TrySetResult();
            await running;
        }

        Assert.NotEqual(first, await EnqueueAsync(otherOperator));
    }

    [Fact]
    public async Task Recovery_resignals_queued_jobs_but_expires_cancels_and_recovers_orphans()
    {
        var lostSignal = await EnqueueAsync(_userId);
        var jobId = (await LoadAttemptAsync(lostSignal)).JobId!.Value;
        var replacementQueue = new JobQueue();
        await RecoverAsync(replacementQueue);
        using var reader = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var signalled = Guid.Empty;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacementQueue.ProcessAllAsync(id =>
        {
            signalled = id;
            reader.Cancel();
            return Task.CompletedTask;
        }, reader.Token));
        Assert.Equal(jobId, signalled);

        await using (var scope = fixture.Services.CreateAsyncScope())
        {
            var service = new JobService(Db(scope), _queue, _clock);
            Assert.True(await service.CancelAsync(jobId, _userId, TestToken));
        }
        Assert.Equal(OnecAttemptStatus.Cancelled, (await LoadAttemptAsync(lostSignal)).Status);

        var expired = await EnqueueAsync(_userId);
        _clock.Now += TimeSpan.FromMinutes(16);
        await RecoverAsync();
        Assert.Equal("queue-expired", (await LoadAttemptAsync(expired)).ErrorCode);

        var abandoned = await EnqueueAsync(_userId);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = Db(scope);
            var attempt = await db.OnecAttempts.SingleAsync(a => a.Id == abandoned);
            attempt.Status = OnecAttemptStatus.Running;
            var job = await db.Jobs.SingleAsync(j => j.Id == attempt.JobId);
            job.Start();
            await db.SaveChangesAsync();
        }
        await RecoverAsync();
        Assert.Equal(OnecAttemptStatus.Interrupted, (await LoadAttemptAsync(abandoned)).Status);

        var orphan = await EnqueueAsync(_userId);
        var orphanJob = (await LoadAttemptAsync(orphan)).JobId!.Value;
        using var afterRestore = fixture.Services.CreateScope();
        var afterDb = Db(afterRestore);
        await afterDb.OnecAttempts.Where(a => a.Id == orphan).ExecuteDeleteAsync();
        await RecoverAsync();
        Assert.Equal(JobStatus.Failed, (await afterDb.Jobs.SingleAsync(j => j.Id == orphanJob)).Status);
    }

    [Fact]
    public async Task Broken_database_session_cancels_the_source_and_prevents_publication()
    {
        var attempt = await EnqueueAsync(_userId);
        var jobId = (await LoadAttemptAsync(attempt)).JobId!.Value;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var remote = new SyntheticSource(async (_, ct) =>
        {
            reading.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { if (ct.IsCancellationRequested) cancelled.TrySetResult(); }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunAsync(jobId, remote, deadline.Token);
        try
        {
            await reading.Task.WaitAsync(deadline.Token);
            using var observer = fixture.Services.CreateScope();
            var db = Db(observer);
            // Убиваем ровно тестовую сессию-владельца, в отдельной БД этого хоста.
            var lockKey = AdvisoryLockKeys.OnecNomenclatureRefresh;
            var terminated = await db.Database.SqlQuery<bool>($"""
                SELECT pg_terminate_backend(pid) AS "Value" FROM pg_locks
                WHERE database = (SELECT oid FROM pg_database WHERE datname = current_database())
                AND locktype = 'advisory' AND classid::bigint = {lockKey >> 32}
                AND objid::bigint = {lockKey & uint.MaxValue} AND objsubid = 1 AND granted
                """).SingleAsync(deadline.Token);
            Assert.True(terminated);
            await cancelled.Task.WaitAsync(deadline.Token);
            await running;
            Assert.Null(await CurrentGenerationAsync(db));
            await RecoverAsync();
            Assert.Equal(OnecAttemptStatus.Interrupted, (await LoadAttemptAsync(attempt)).Status);
        }
        finally
        {
            await deadline.CancelAsync();
            await running;
        }
    }

    private async Task<Guid> EnqueueAsync(Guid userId, OnecSnapshotScope directions = OnecSnapshotScope.Stock)
    {
        using var scope = fixture.Services.CreateScope();
        var db = Db(scope);
        var jobs = new JobService(db, _queue, _clock);
        return await new OnecRefreshService(db, jobs, _queue, _resolver, _clock,
            scope.ServiceProvider.GetRequiredService<OnecPasswordProtector>()).EnqueueAsync(userId, TestToken, directions);
    }

    private async Task RunAsync(Guid jobId, SyntheticSource source, CancellationToken ct = default,
        OnecSnapshotScope scope = OnecSnapshotScope.Stock, Func<OnecSnapshotScope>? permissions = null)
    {
        using var services = fixture.Services.CreateScope();
        var worker = new OnecRefreshWorker(Db(services), _resolver, new OnecNomenclatureReader(source),
            _clock, NullLogger<OnecRefreshWorker>.Instance, services.ServiceProvider.GetRequiredService<OnecPasswordProtector>(),
            new RefreshAllowed(permissions ?? (() => scope)));
        await worker.RunAsync(jobId, ct);
    }

    private sealed class RefreshAllowed(Func<OnecSnapshotScope> permissions) : IOnecRefreshAccess
    {
        public Task<OnecSnapshotScope> RefreshScopeAsync(Guid userId) => Task.FromResult(permissions());
    }

    private async Task RecoverAsync(JobQueue? queue = null)
    {
        using var scope = fixture.Services.CreateScope();
        await new OnecRefreshRecovery(Db(scope), queue ?? _queue, _clock).ReconcileAsync(TestToken);
    }

    private async Task<OnecAttempt> LoadAttemptAsync(Guid id)
    {
        using var scope = fixture.Services.CreateScope();
        return await Db(scope).OnecAttempts.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    private Task<Guid?> CurrentGenerationAsync(AppDbContext db) => db.OnecSources
        .Where(source => source.Id == _sourceId).Select(source => source.CurrentGenerationId).SingleAsync();

    private static AppDbContext Db(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AppDbContext>();

    private sealed class SyntheticSource(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? respond = null)
        : HttpMessageHandler, IHttpClientFactory
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            return respond?.Invoke(request, ct) ?? Task.FromResult(EmptyOrMetadata(request));
        }

        internal static HttpResponseMessage EmptyOrMetadata(HttpRequestMessage request)
        {
            var metadata = request.RequestUri!.AbsolutePath.EndsWith("/$metadata", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(metadata
                    ? File.ReadAllText(Path.Combine(SourceTree.SolutionDir, "BHS.CRG.Tests", "Onec", "Fixtures", "Unf", "metadata.xml"))
                    : """{"value":[]}""", Encoding.UTF8, metadata ? "application/xml" : "application/json"),
            };
        }
    }
}


public sealed class OnecNomenclatureRefreshHost : IntegrationTestFixture
{
    private static readonly string ConnectionString = TestDatabases.ConnectionString("onec_refresh");
    protected override string HostConnectionString => ConnectionString;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        var overrides = new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = ConnectionString };
        builder.UseSetting("ConnectionStrings:Postgres", ConnectionString);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(overrides));
        builder.ConfigureServices(services =>
        {
            services.RemoveJobRunner();
            foreach (var registration in services.Where(d => d.ImplementationType == typeof(OnecRefreshRecoveryLoop)).ToArray())
                services.Remove(registration);
        });
    }
}
