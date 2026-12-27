using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LoginBackend.controller;
using LoginBackend.model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LoginBackend.Tests;

public sealed class ActivityTestHost : IAsyncLifetime
{
    internal const int MaxPoints = 4;
    private readonly AccountDatabase _database = new();

    public WebApplication App { get; private set; } = null!;
    public string ValidationToken { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _database.InitializeAsync();
        App = AccountDatabase.BuildTestApplication(
            _database.ConnectionString,
            relaxedRateLimits: true,
            configure: builder => builder.Configuration["ActivityUpload:MaxPoints"] = MaxPoints.ToString());
        await App.StartAsync();

        using var client = App.GetTestClient();
        ValidationToken = await ActivityTests.CreateSession(client);
    }

    public async Task DisposeAsync()
    {
        if (App is not null)
            await App.DisposeAsync();
        await _database.DisposeAsync();
    }
}

public sealed class ActivityTests : IClassFixture<ActivityTestHost>, IDisposable
{
    private const string Path = "/api/activities";
    private const int MaxPoints = ActivityTestHost.MaxPoints;
    private readonly ActivityTestHost _host;
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    public ActivityTests(ActivityTestHost host)
    {
        _host = host;
        _app = host.App;
        _client = _app.GetTestClient();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown-token")]
    public async Task AllActivityRoutesRequireAValidSession(string? token)
    {
        var activity = NewActivity();
        using var upload = await Send(HttpMethod.Post, Path, token, JsonContent.Create(activity));
        using var list = await Send(HttpMethod.Get, Path, token);
        using var detail = await Send(HttpMethod.Get, $"{Path}/{activity.Id}", token);
        using var delete = await Send(HttpMethod.Delete, $"{Path}/{activity.Id}", token);
        using var patch = await Send(HttpMethod.Patch, $"{Path}/{activity.Id}", token,
            JsonContent.Create(new { archived = true }));
        using var changes = await Send(HttpMethod.Get, $"{Path}/changes", token);
        foreach (var response in new[] { upload, list, detail, delete, patch, changes })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }
    }

    [Fact]
    public async Task GzipUploadRoundTripsOrderedPointsAndPauses()
    {
        var token = await CreateSession();
        var activity = NewActivity() with
        {
            Points = [new(51.5, -0.12, 0), new(51.52, -0.14, 500), new(51.51, -0.13, 500), new(51.53, -0.15, 1000)],
            Pauses = [new(100, 250), new(600, 800)]
        };
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
            await JsonSerializer.SerializeAsync(gzip, activity, JsonSerializerOptions.Web);
        using var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");

        using var created = await Send(HttpMethod.Post, Path, token, content);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(Summary(activity), await created.Content.ReadFromJsonAsync<ActivitySummary>());
        var location = created.Headers.Location;
        Assert.NotNull(location);
        var detail = await Read<ActivityDetail>(location.ToString(), token);
        Assert.Equal(Summary(activity),
            new ActivitySummary(detail.Id, detail.StartedAt, detail.DurationMs, detail.ActiveDurationMs, detail.DistanceMeters));
        Assert.Equal(TimeSpan.Zero, detail.StartedAt.Offset);
        Assert.Equal(activity.Points!.ToArray(), detail.Points);
        Assert.Equal(activity.Pauses!.ToArray(), detail.Pauses);
        Assert.Equal(650, detail.ActiveDurationMs);
    }

    [Fact]
    public async Task RetryReturnsTheOriginalWithoutReplacingIt()
    {
        var token = await CreateSession();
        var original = NewActivity();
        await Upload(original, token);
        var retry = original with
        {
            StartedAt = original.StartedAt.AddHours(1), DurationMs = 2000,
            Points = [new(10, 20, 0), new(11, 21, 2000)], Pauses = [new(100, 500)]
        };
        using var response = await Send(HttpMethod.Post, Path, token, JsonContent.Create(retry));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Summary(original), await response.Content.ReadFromJsonAsync<ActivitySummary>());
        Assert.Equal(Summary(original), Assert.Single(await Read<ActivitySummary[]>(Path, token)));

        var detail = await Read<ActivityDetail>($"{Path}/{original.Id}", token);
        Assert.Equal(original.Points!.ToArray(), detail.Points);
        Assert.Empty(detail.Pauses);
        Assert.Equal(original.DurationMs, detail.ActiveDurationMs);
    }

    [Fact]
    public async Task AccountsCanIndependentlySaveTheSameClientId()
    {
        var owner = await CreateSession();
        var other = await CreateSession();
        var activity = NewActivity();
        await Upload(activity, owner);
        using var hidden = await Send(HttpMethod.Get, $"{Path}/{activity.Id}", other);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Empty(await Read<ActivitySummary[]>(Path, other));

        var otherActivity = activity with { StartedAt = activity.StartedAt.AddDays(1) };
        await Upload(otherActivity, other);
        Assert.Equal(Summary(activity), Assert.Single(await Read<ActivitySummary[]>(Path, owner)));
        Assert.Equal(Summary(otherActivity), Assert.Single(await Read<ActivitySummary[]>(Path, other)));
        Assert.Equal(otherActivity.StartedAt, (await Read<ActivityDetail>($"{Path}/{activity.Id}", other)).StartedAt);
    }

    [Fact]
    public async Task DeleteRemovesActivityAndPointsIsIdempotentAndIsolated()
    {
        var owner = await CreateSession();
        var other = await CreateSession();
        var activity = NewActivity();
        await Upload(activity, owner);
        await Upload(activity, other);

        using (var deleted = await Send(HttpMethod.Delete, $"{Path}/{activity.Id}", owner))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using (var missing = await Send(HttpMethod.Get, $"{Path}/{activity.Id}", owner))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty(await Read<ActivitySummary[]>(Path, owner));

        using (var retry = await Send(HttpMethod.Delete, $"{Path}/{activity.Id}", owner))
            Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
        var unknownId = Guid.NewGuid();
        using (var unknown = await Send(HttpMethod.Delete, $"{Path}/{unknownId}", owner))
            Assert.Equal(HttpStatusCode.NoContent, unknown.StatusCode);

        Assert.Equal(Summary(activity), Assert.Single(await Read<ActivitySummary[]>(Path, other)));
        Assert.Equal(activity.Points!.ToArray(), (await Read<ActivityDetail>($"{Path}/{activity.Id}", other)).Points);

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
        var tombstone = Assert.Single(await db.ActivityDeletions.AsNoTracking()
            .Where(x => x.Id == activity.Id || x.Id == unknownId).ToListAsync());
        Assert.Equal(activity.Id, tombstone.Id);
        Assert.Equal(1, await db.Activities.AsNoTracking().CountAsync(x => x.Id == activity.Id));
    }

    [Fact]
    public async Task ListPaginatesNewestFirstAndBreaksTiesById()
    {
        var token = await CreateSession();
        var first = NewActivity() with { Id = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        var second = first with { Id = Guid.Parse("00000000-0000-0000-0000-000000000002") };
        var oldest = NewActivity() with { StartedAt = first.StartedAt.AddDays(-1) };
        await Upload(second, token);
        await Upload(oldest, token);
        await Upload(first, token);

        Assert.Equal(new[] { Summary(first), Summary(second), Summary(oldest) }, await Read<ActivitySummary[]>(Path, token));
        Assert.Equal(Summary(second), Assert.Single(await Read<ActivitySummary[]>($"{Path}?offset=1&limit=1", token)));
        Assert.Empty(await Read<ActivitySummary[]>($"{Path}?offset=3&limit=1", token));
    }

    [Fact]
    public async Task ArchiveAndRestorePersistsFlagFiltersHistoryAndPreservesRoute()
    {
        var token = await CreateSession();
        var other = await CreateSession();
        var keep = NewActivity();
        var archive = NewActivity() with { StartedAt = keep.StartedAt.AddDays(-1) };
        await Upload(keep, token);
        await Upload(archive, token);
        await Upload(archive, other);

        async Task<ActivitySummary> SetArchived(string session, Guid id, bool archived)
        {
            using var response = await Send(HttpMethod.Patch, $"{Path}/{id}", session,
                JsonContent.Create(new { archived }));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Assert.IsType<ActivitySummary>(await response.Content.ReadFromJsonAsync<ActivitySummary>());
        }

        Assert.Equal(Summary(archive) with { Archived = true }, await SetArchived(token, archive.Id, true));
        Assert.Equal(Summary(keep), Assert.Single(await Read<ActivitySummary[]>($"{Path}?archived=false", token)));
        Assert.Equal(Summary(archive) with { Archived = true },
            Assert.Single(await Read<ActivitySummary[]>($"{Path}?archived=true", token)));
        Assert.Equal(new[] { Summary(keep), Summary(archive) with { Archived = true } },
            await Read<ActivitySummary[]>(Path, token));

        var detail = await Read<ActivityDetail>($"{Path}/{archive.Id}", token);
        Assert.True(detail.Archived);
        Assert.Equal(archive.Points!.ToArray(), detail.Points);
        // Another account's activity with the same client ID is unaffected.
        Assert.False((await Read<ActivityDetail>($"{Path}/{archive.Id}", other)).Archived);

        Assert.Equal(Summary(archive), await SetArchived(token, archive.Id, false));
        Assert.Empty(await Read<ActivitySummary[]>($"{Path}?archived=true", token));
        Assert.Equal(2, (await Read<ActivitySummary[]>($"{Path}?archived=false", token)).Length);

        using var missing = await Send(HttpMethod.Patch, $"{Path}/{Guid.NewGuid()}", token,
            JsonContent.Create(new { archived = true }));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var invalid = await Send(HttpMethod.Patch, $"{Path}/{keep.Id}", token,
            JsonContent.Create(new { }));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task UploadAndDetailRoundTripOptionalPointTelemetryAndSummaryMetrics()
    {
        var token = await CreateSession();
        var activity = NewActivity() with
        {
            Points =
            [
                new(51.5, -0.12, 0, 12.5, 3.5f, 2.75f, 0),
                new(51.51, -0.13, 400),
                new(51.52, -0.14, 800, Altitude: -3.25, Segment: 1),
                new(51.53, -0.15, 1000, VerticalAccuracy: 8f, Speed: 0f, Segment: 1)
            ],
            Pauses = [new(100, 250)],
            DistanceMeters = 123.4
        };
        await Upload(activity, token);

        var expected = new ActivitySummary(activity.Id, activity.StartedAt.ToUniversalTime(), 1000, 850, 123.4);
        Assert.Equal(expected, Assert.Single(await Read<ActivitySummary[]>(Path, token)));
        var detail = await Read<ActivityDetail>($"{Path}/{activity.Id}", token);
        Assert.Equal(850, detail.ActiveDurationMs);
        Assert.Equal(123.4, detail.DistanceMeters);
        Assert.Equal(activity.Points!.ToArray(), detail.Points);
        Assert.Null(detail.Points[1].Altitude);
        Assert.Null(detail.Points[1].Speed);
    }

    [Fact]
    public async Task UploadComputesDistanceWhenOmittedSkippingGapsAndSegmentBreaks()
    {
        var token = await CreateSession();
        var activity = NewActivity() with
        {
            DurationMs = 30_000,
            Points =
            [
                new(0, 0, 0), new(0.0001, 0, 10_000),
                new(10, 10, 20_000, Segment: 1), new(10.0001, 10, 30_000, Segment: 1)
            ],
            DistanceMeters = null
        };
        await Upload(activity, token);

        // Two ~11.12 m legs; the jump between segments is excluded.
        var summary = Assert.Single(await Read<ActivitySummary[]>(Path, token));
        Assert.InRange(summary.DistanceMeters, 22.0, 22.5);
    }

    [Fact]
    public async Task ChangesFeedReconcilesUploadsArchivesDeletionsPaginationAndIsolation()
    {
        var token = await CreateSession();
        var other = await CreateSession();
        var empty = await Read<ActivityChanges>($"{Path}/changes?cursor=0", token);
        Assert.Equal(new ActivityChanges(0, false, [], []), empty with { Upserted = [], Deleted = [] });

        var a = NewActivity();
        var b = NewActivity();
        await Upload(a, token);
        await Upload(b, token);
        var first = await Read<ActivityChanges>($"{Path}/changes?cursor=0&limit=1", token);
        Assert.True(first.HasMore);
        var second = await Read<ActivityChanges>($"{Path}/changes?cursor={first.Cursor}&limit=1", token);
        Assert.False(second.HasMore);
        Assert.Equal(new[] { a.Id, b.Id }.Order(),
            first.Upserted.Concat(second.Upserted).Select(x => x.Id).Order());

        using (var archived = await Send(HttpMethod.Patch, $"{Path}/{a.Id}", token,
            JsonContent.Create(new { archived = true })))
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        using (var deleted = await Send(HttpMethod.Delete, $"{Path}/{b.Id}", token))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await Upload(NewActivity(), other);

        var changes = await Read<ActivityChanges>($"{Path}/changes?cursor={second.Cursor}", token);
        var upserted = Assert.Single(changes.Upserted);
        Assert.Equal(a.Id, upserted.Id);
        Assert.True(upserted.Archived);
        Assert.Equal(b.Id, Assert.Single(changes.Deleted));
        Assert.False(changes.HasMore);
        Assert.True(changes.Cursor > second.Cursor);

        var caughtUp = await Read<ActivityChanges>($"{Path}/changes?cursor={changes.Cursor}", token);
        Assert.Empty(caughtUp.Upserted);
        Assert.Empty(caughtUp.Deleted);
        Assert.Equal(changes.Cursor, caughtUp.Cursor);
    }

    [Theory]
    [InlineData("cursor=-1")]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    public async Task InvalidChangesQueryIsRejected(string query)
    {
        using var response = await Send(HttpMethod.Get, $"{Path}/changes?{query}", _host.ValidationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("offset=-1")]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    public async Task InvalidPaginationIsRejected(string query)
    {
        using var response = await Send(HttpMethod.Get, $"{Path}?{query}", _host.ValidationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("empty id")]
    [InlineData("missing start")]
    [InlineData("zero duration")]
    [InlineData("missing points")]
    [InlineData("too few points")]
    [InlineData("too many points")]
    [InlineData("invalid latitude")]
    [InlineData("invalid longitude")]
    [InlineData("decreasing point times")]
    [InlineData("point after finish")]
    [InlineData("overlapping pauses")]
    [InlineData("pause after finish")]
    [InlineData("empty pause")]
    [InlineData("negative distance")]
    [InlineData("negative vertical accuracy")]
    [InlineData("negative speed")]
    [InlineData("negative segment")]
    public async Task InvalidUploadIsRejectedWithoutSavingAnActivity(string invalidField)
    {
        var token = _host.ValidationToken;
        var valid = NewActivity();
        var activity = invalidField switch
        {
            "empty id" => valid with { Id = Guid.Empty },
            "missing start" => valid with { StartedAt = default },
            "zero duration" => valid with { DurationMs = 0 },
            "missing points" => valid with { Points = null },
            "too few points" => valid with { Points = [new(0, 0, 0)] },
            "too many points" => valid with { Points = Enumerable.Repeat<TimedPoint?>(new(0, 0, 0), MaxPoints + 1).ToList() },
            "invalid latitude" => valid with { Points = [new(91, 0, 0), new(0, 0, 1000)] },
            "invalid longitude" => valid with { Points = [new(0, -181, 0), new(0, 0, 1000)] },
            "decreasing point times" => valid with { Points = [new(0, 0, 500), new(0, 0, 499)] },
            "point after finish" => valid with { Points = [new(0, 0, 0), new(0, 0, 1001)] },
            "overlapping pauses" => valid with { Pauses = [new(100, 300), new(299, 400)] },
            "pause after finish" => valid with { Pauses = [new(900, 1001)] },
            "empty pause" => valid with { Pauses = [new(100, 100)] },
            "negative distance" => valid with { DistanceMeters = -1 },
            "negative vertical accuracy" => valid with { Points = [new(0, 0, 0, VerticalAccuracy: -1f), new(0, 0, 1000)] },
            "negative speed" => valid with { Points = [new(0, 0, 0, Speed: -1f), new(0, 0, 1000)] },
            "negative segment" => valid with { Points = [new(0, 0, 0, Segment: -1), new(0, 0, 1000)] },
            _ => throw new ArgumentOutOfRangeException(nameof(invalidField))
        };
        using var response = await Send(HttpMethod.Post, Path, token, JsonContent.Create(activity));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await Read<ActivitySummary[]>(Path, token));
    }

    [Fact]
    public async Task UnsupportedUploadEncodingAdvertisesGzip()
    {
        var token = _host.ValidationToken;
        using var content = JsonContent.Create(NewActivity());
        content.Headers.ContentEncoding.Add("br");
        using var response = await Send(HttpMethod.Post, Path, token, content);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Accept-Encoding", out var encodings));
        Assert.Equal("gzip", Assert.Single(encodings));
        Assert.Empty(await Read<ActivitySummary[]>(Path, token));
    }

    private static SaveActivity NewActivity() => new(Guid.NewGuid(),
        new DateTimeOffset(2025, 5, 1, 12, 0, 0, TimeSpan.FromHours(2)), 1000,
        [new(51.5, -0.12, 0), new(51.51, -0.13, 1000)], DistanceMeters: 1500);

    private static ActivitySummary Summary(SaveActivity activity) =>
        new(activity.Id, activity.StartedAt.ToUniversalTime(), activity.DurationMs,
            activity.DurationMs - (activity.Pauses?.Sum(p => p!.EndElapsedMs - p.StartElapsedMs) ?? 0),
            activity.DistanceMeters ?? 0);

    private async Task Upload(SaveActivity activity, string token)
    {
        using var response = await Send(HttpMethod.Post, Path, token, JsonContent.Create(activity));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<T> Read<T>(string path, string token)
    {
        using var response = await Send(HttpMethod.Get, path, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>());
    }

    private Task<string> CreateSession() => CreateSession(_client);

    internal static async Task<string> CreateSession(HttpClient client)
    {
        var credentials = new { name = $"activity-test-{Guid.NewGuid():N}", password = "an activity test password" };
        using var registered = await client.PostAsJsonAsync("/api/register", credentials);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        using var login = await client.PostAsJsonAsync("/api/login/user", credentials);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var tokens = Assert.IsType<AuthTokens>(await login.Content.ReadFromJsonAsync<AuthTokens>());
        return tokens.AccessToken;
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? token, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    public void Dispose() => _client.Dispose();
}
