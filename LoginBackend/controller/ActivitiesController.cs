using System.Security.Claims;
using System.Text.Json.Serialization;
using LoginBackend.model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using Npgsql;

namespace LoginBackend.controller;

[ApiController]
[Authorize]
[Route("api/activities")]
public sealed class ActivitiesController(UserDatabase database, IOptions<ActivityUploadLimits> limits) : ControllerBase
{
    private string OwnerId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpPost]
    [ActivityUpload]
    public async Task<ActionResult<ActivitySummary>> Save(SaveActivity request, CancellationToken cancellationToken)
    {
        var maxPoints = limits.Value.MaxPoints;
        if (request.Id == Guid.Empty || request.StartedAt == default || request.DurationMs <= 0
            || request.Points is not { Count: >= 2 } || request.Points.Count > maxPoints)
        {
            return BadRequest($"Provide an ID, start time, positive duration and 2–{maxPoints} points.");
        }

        var pauses = new List<PauseInterval>();
        long previousPauseEnd = 0;
        foreach (var pause in request.Pauses ?? [])
        {
            if (pause is null || pause.StartElapsedMs < previousPauseEnd
                || pause.EndElapsedMs <= pause.StartElapsedMs || pause.EndElapsedMs > request.DurationMs)
            {
                return BadRequest("Pauses must be ordered, non-overlapping intervals within the activity duration.");
            }

            pauses.Add(pause);
            previousPauseEnd = pause.EndElapsedMs;
        }

        var activity = new Activity
        {
            OwnerId = OwnerId,
            Id = request.Id,
            StartedAt = request.StartedAt.ToUniversalTime(),
            DurationMs = request.DurationMs,
            MetadataJson = pauses.Count == 0 ? "{}" : new ActivityMetadata(pauses.ToArray()).ToJson()
        };
        long previous = 0;
        foreach (var sample in request.Points)
        {
            if (sample is null || !double.IsFinite(sample.Lat) || sample.Lat is < -90 or > 90
                || !double.IsFinite(sample.Lon) || sample.Lon is < -180 or > 180
                || sample.ElapsedMs < previous || sample.ElapsedMs > activity.DurationMs)
            {
                return BadRequest("Points must have valid coordinates and nondecreasing times within the activity.");
            }

            activity.Points.Add(new ActivityPoint
            {
                SampleIndex = activity.Points.Count,
                ElapsedMs = sample.ElapsedMs,
                Position = new Point(sample.Lon, sample.Lat) { SRID = 4326 }
            });
            previous = sample.ElapsedMs;
        }

        database.Activities.Add(activity);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "activities_owner_client_id_key" })
        {
            // A retry never overwrites the original upload, even if requests arrive together.
            var existing = await Summaries(OwnedActivities().Where(x => x.Id == request.Id))
                .SingleAsync(cancellationToken);
            return Ok(existing);
        }
        await database.ActivityDeletions
            .Where(x => x.OwnerId == OwnerId && x.Id == activity.Id)
            .ExecuteDeleteAsync(cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = activity.Id },
            new ActivitySummary(activity.Id, activity.StartedAt, activity.DurationMs));
    }

    [HttpGet]
    public async Task<ActionResult<List<ActivitySummary>>> List(
        CancellationToken cancellationToken, int offset = 0, int limit = 50, bool? archived = null)
    {
        if (offset < 0 || limit is < 1 or > 100)
            return BadRequest("Offset must be nonnegative and limit must be between 1 and 100.");

        var owned = OwnedActivities();
        if (archived is { } wanted)
            owned = owned.Where(x => x.Archived == wanted);
        var page = owned.OrderByDescending(x => x.StartedAt).ThenBy(x => x.Id)
            .Skip(offset).Take(limit);
        return await Summaries(page).ToListAsync(cancellationToken);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ActivityDetail>> Get(Guid id, CancellationToken cancellationToken)
    {
        var activity = await OwnedActivities().Include(x => x.Points.OrderBy(p => p.SampleIndex))
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (activity is null)
            return NotFound();

        var pauses = ActivityMetadata.FromJson(activity.MetadataJson).Pauses ?? [];
        var activeDurationMs = activity.DurationMs - pauses.Sum(p => p.EndElapsedMs - p.StartElapsedMs);
        return new ActivityDetail(activity.Id, activity.StartedAt, activity.DurationMs,
            activity.Points.Select(p => new TimedPoint(p.Position.Y, p.Position.X, p.ElapsedMs)).ToArray(),
            pauses, activeDurationMs, activity.Archived);
    }

    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<ActivitySummary>> Update(
        Guid id, UpdateActivity request, CancellationToken cancellationToken)
    {
        var updated = await database.Activities.Where(x => x.OwnerId == OwnerId && x.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Archived, request.Archived), cancellationToken);
        if (updated == 0)
            return NotFound();

        return await Summaries(OwnedActivities().Where(x => x.Id == id)).SingleAsync(cancellationToken);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var deleted = await database.Activities
            .Where(x => x.OwnerId == OwnerId && x.Id == id)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
        {
            await database.ActivityDeletions
                .Where(x => x.OwnerId == OwnerId && x.Id == id)
                .ExecuteDeleteAsync(cancellationToken);
            database.ActivityDeletions.Add(new ActivityDeletion
            {
                OwnerId = OwnerId,
                Id = id,
                DeletedAt = DateTimeOffset.UtcNow
            });
            await database.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    private IQueryable<Activity> OwnedActivities() =>
        database.Activities.AsNoTracking().Where(x => x.OwnerId == OwnerId);

    private static IQueryable<ActivitySummary> Summaries(IQueryable<Activity> activities) =>
        activities.Select(x => new ActivitySummary(x.Id, x.StartedAt, x.DurationMs, x.Archived));
}

public sealed record SaveActivity(Guid Id, DateTimeOffset StartedAt, long DurationMs, List<TimedPoint?>? Points,
    List<PauseInterval?>? Pauses = null);
public sealed record TimedPoint(
    [property: JsonRequired] double Lat,
    [property: JsonRequired] double Lon,
    [property: JsonRequired] long ElapsedMs);
public sealed record ActivitySummary(Guid Id, DateTimeOffset StartedAt, long DurationMs, bool Archived = false);
public sealed record UpdateActivity([property: JsonRequired] bool Archived);
public sealed record ActivityDetail(Guid Id, DateTimeOffset StartedAt, long DurationMs, TimedPoint[] Points,
    PauseInterval[] Pauses, long ActiveDurationMs, bool Archived = false);
