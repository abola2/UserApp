using LoginBackend.controller;
using LoginBackend.model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using Npgsql;

namespace LoginBackend.service;

public sealed class ActivityService(UserDatabase database, IOptions<ActivityUploadLimits> limits)
{
    public async Task<SaveActivityResult> Save(string ownerId, SaveActivity request, CancellationToken cancellationToken)
    {
        var maxPoints = limits.Value.MaxPoints;
        if (request.Id == Guid.Empty || request.StartedAt == default || request.DurationMs <= 0
            || request.Points is not { Count: >= 2 } || request.Points.Count > maxPoints)
        {
            return SaveActivityResult.Invalid($"Provide an ID, start time, positive duration and 2–{maxPoints} points.");
        }

        if (request.DistanceMeters is { } declared && (!double.IsFinite(declared) || declared < 0))
            return SaveActivityResult.Invalid("Distance must be a nonnegative number of meters.");

        var pauses = new List<PauseInterval>();
        long previousPauseEnd = 0;
        foreach (var pause in request.Pauses ?? [])
        {
            if (pause is null || pause.StartElapsedMs < previousPauseEnd
                || pause.EndElapsedMs <= pause.StartElapsedMs || pause.EndElapsedMs > request.DurationMs)
            {
                return SaveActivityResult.Invalid("Pauses must be ordered, non-overlapping intervals within the activity duration.");
            }

            pauses.Add(pause);
            previousPauseEnd = pause.EndElapsedMs;
        }

        var activity = new Activity
        {
            OwnerId = ownerId,
            Id = request.Id,
            StartedAt = request.StartedAt.ToUniversalTime(),
            DurationMs = request.DurationMs,
            ActiveDurationMs = request.DurationMs - pauses.Sum(p => p.EndElapsedMs - p.StartElapsedMs),
            DistanceMeters = request.DistanceMeters ?? 0,
            MetadataJson = pauses.Count == 0 ? "{}" : new ActivityMetadata(pauses.ToArray()).ToJson()
        };
        long previous = 0;
        foreach (var sample in request.Points)
        {
            if (sample is null || !double.IsFinite(sample.Lat) || sample.Lat is < -90 or > 90
                || !double.IsFinite(sample.Lon) || sample.Lon is < -180 or > 180
                || sample.ElapsedMs < previous || sample.ElapsedMs > activity.DurationMs)
            {
                return SaveActivityResult.Invalid("Points must have valid coordinates and nondecreasing times within the activity.");
            }

            if (sample.Altitude is { } altitude && !double.IsFinite(altitude)
                || sample.VerticalAccuracy is { } accuracy && (!float.IsFinite(accuracy) || accuracy < 0)
                || sample.Speed is { } speed && (!float.IsFinite(speed) || speed < 0)
                || sample.Segment < 0)
            {
                return SaveActivityResult.Invalid("Altitude, vertical accuracy, speed and segment must be finite and nonnegative where required.");
            }

            activity.Points.Add(new ActivityPoint
            {
                SampleIndex = activity.Points.Count,
                ElapsedMs = sample.ElapsedMs,
                Position = new Point(sample.Lon, sample.Lat) { SRID = 4326 },
                Altitude = sample.Altitude,
                VerticalAccuracy = sample.VerticalAccuracy,
                Speed = sample.Speed,
                Segment = sample.Segment
            });
            previous = sample.ElapsedMs;
        }

        if (request.DistanceMeters is null)
            activity.DistanceMeters = ComputeDistanceMeters(request.Points!);

        database.Activities.Add(activity);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "activities_owner_client_id_key" })
        {
            // A retry never overwrites the original upload, even if requests arrive together.
            var existing = await Summaries(OwnedActivities(ownerId).Where(x => x.Id == request.Id))
                .SingleAsync(cancellationToken);
            return SaveActivityResult.Existing(existing);
        }

        await database.ActivityDeletions
            .Where(x => x.OwnerId == ownerId && x.Id == activity.Id)
            .ExecuteDeleteAsync(cancellationToken);

        return SaveActivityResult.Added(new ActivitySummary(
            activity.Id,
            activity.StartedAt,
            activity.DurationMs,
            activity.ActiveDurationMs,
            activity.DistanceMeters));
    }

    public Task<List<ActivitySummary>> List(
        string ownerId, int offset, int limit, bool? archived, CancellationToken cancellationToken)
    {
        var owned = OwnedActivities(ownerId);
        if (archived is { } wanted)
            owned = owned.Where(x => x.Archived == wanted);
        var page = owned.OrderByDescending(x => x.StartedAt).ThenBy(x => x.Id)
            .Skip(offset).Take(limit);
        return Summaries(page).ToListAsync(cancellationToken);
    }

    public async Task<ActivityChanges> Changes(
        string ownerId, long cursor, int limit, CancellationToken cancellationToken)
    {
        var upserted = await OwnedActivities(ownerId).Where(x => x.ChangeSeq > cursor)
            .OrderBy(x => x.ChangeSeq).Take(limit + 1)
            .Select(x => new
            {
                x.ChangeSeq, x.Id, x.StartedAt, x.DurationMs, x.ActiveDurationMs, x.DistanceMeters, x.Archived
            })
            .ToListAsync(cancellationToken);
        var deleted = await database.ActivityDeletions.AsNoTracking()
            .Where(x => x.OwnerId == ownerId && x.ChangeSeq > cursor)
            .OrderBy(x => x.ChangeSeq).Take(limit + 1)
            .Select(x => new { x.ChangeSeq, x.Id })
            .ToListAsync(cancellationToken);

        var merged = upserted.Select(x => (x.ChangeSeq, Summary: (ActivitySummary?)new ActivitySummary(x.Id,
                x.StartedAt, x.DurationMs, x.ActiveDurationMs, x.DistanceMeters, x.Archived), Deleted: (Guid?)null))
            .Concat(deleted.Select(x => (x.ChangeSeq, Summary: (ActivitySummary?)null, Deleted: (Guid?)x.Id)))
            .OrderBy(x => x.ChangeSeq)
            .ToList();
        var page = merged.Take(limit).ToList();
        return new ActivityChanges(
            page.Count == 0 ? cursor : page[^1].ChangeSeq,
            merged.Count > limit,
            page.Where(x => x.Summary is not null).Select(x => x.Summary!).ToArray(),
            page.Where(x => x.Deleted is not null).Select(x => x.Deleted!.Value).ToArray());
    }

    public async Task<ActivityDetail?> Get(string ownerId, Guid id, CancellationToken cancellationToken)
    {
        var activity = await OwnedActivities(ownerId).Include(x => x.Points.OrderBy(p => p.SampleIndex))
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (activity is null)
            return null;

        var pauses = ActivityMetadata.FromJson(activity.MetadataJson).Pauses ?? [];
        return new ActivityDetail(activity.Id, activity.StartedAt, activity.DurationMs, activity.ActiveDurationMs,
            activity.DistanceMeters,
            activity.Points.Select(p => new TimedPoint(p.Position.Y, p.Position.X, p.ElapsedMs,
                p.Altitude, p.VerticalAccuracy, p.Speed, p.Segment)).ToArray(),
            pauses, activity.Archived);
    }

    public async Task<ActivitySummary?> Update(
        string ownerId, Guid id, bool archived, CancellationToken cancellationToken)
    {
        var updated = await database.Activities.Where(x => x.OwnerId == ownerId && x.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Archived, archived), cancellationToken);
        if (updated == 0)
            return null;

        return await Summaries(OwnedActivities(ownerId).Where(x => x.Id == id)).SingleAsync(cancellationToken);
    }

    public async Task Delete(string ownerId, Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var deleted = await database.Activities
            .Where(x => x.OwnerId == ownerId && x.Id == id)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
        {
            await database.ActivityDeletions
                .Where(x => x.OwnerId == ownerId && x.Id == id)
                .ExecuteDeleteAsync(cancellationToken);
            database.ActivityDeletions.Add(new ActivityDeletion
            {
                OwnerId = ownerId,
                Id = id,
                DeletedAt = DateTimeOffset.UtcNow
            });
            await database.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private IQueryable<Activity> OwnedActivities(string ownerId) =>
        database.Activities.AsNoTracking().Where(x => x.OwnerId == ownerId);

    private static IQueryable<ActivitySummary> Summaries(IQueryable<Activity> activities) =>
        activities.Select(x => new ActivitySummary(x.Id, x.StartedAt, x.DurationMs, x.ActiveDurationMs,
            x.DistanceMeters, x.Archived));

    // Mirrors the Android recorder: skip gaps over five minutes, segment breaks and implausible speeds.
    private static double ComputeDistanceMeters(IReadOnlyList<TimedPoint?> points)
    {
        const double earthRadiusMeters = 6_371_000.0;
        const long maxGapMs = 300_000;
        const double maxSpeedMetersPerSecond = 25.0;
        double total = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var from = points[i - 1]!;
            var to = points[i]!;
            var deltaMs = to.ElapsedMs - from.ElapsedMs;
            if (to.Segment != from.Segment || deltaMs <= 0 || deltaMs > maxGapMs)
                continue;

            // Haversine great-circle distance (in meters) between two lat/lon points on a sphere:
            // convert degrees to radians, compute the chord-length term `a`, then arc length `2 * R * asin(sqrt(a))`.
            var lat1 = from.Lat * Math.PI / 180;
            var lat2 = to.Lat * Math.PI / 180;
            var dLat = lat2 - lat1;
            var dLon = (to.Lon - from.Lon) * Math.PI / 180;
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            var meters = 2 * earthRadiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(a)));

            // Only count the leg if its implied speed (m/s) is plausible, filtering out GPS teleport spikes.
            if (meters * 1000.0 / deltaMs <= maxSpeedMetersPerSecond)
                total += meters;
        }

        return total;
    }
}

public sealed record SaveActivityResult(ActivitySummary? Summary, bool Created, string? ValidationError = null)
{
    public static SaveActivityResult Invalid(string error) => new(null, false, error);
    public static SaveActivityResult Existing(ActivitySummary summary) => new(summary, false);
    public static SaveActivityResult Added(ActivitySummary summary) => new(summary, true);
}
