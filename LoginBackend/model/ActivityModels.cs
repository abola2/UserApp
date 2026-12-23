using System.Text.Json.Serialization;

namespace LoginBackend.model;

public sealed record SaveActivity(Guid Id, DateTimeOffset StartedAt, long DurationMs, List<TimedPoint?>? Points,
    List<PauseInterval?>? Pauses = null, double? DistanceMeters = null);

public sealed record TimedPoint(
    [property: JsonRequired] double Lat,
    [property: JsonRequired] double Lon,
    [property: JsonRequired] long ElapsedMs,
    double? Altitude = null,
    float? VerticalAccuracy = null,
    float? Speed = null,
    int Segment = 0);

public sealed record ActivitySummary(Guid Id, DateTimeOffset StartedAt, long DurationMs, long ActiveDurationMs,
    double DistanceMeters, bool Archived = false);

public sealed record UpdateActivity([property: JsonRequired] bool Archived);

public sealed record ActivityChanges(long Cursor, bool HasMore, ActivitySummary[] Upserted, Guid[] Deleted);

public sealed record ActivityDetail(Guid Id, DateTimeOffset StartedAt, long DurationMs, long ActiveDurationMs,
    double DistanceMeters, TimedPoint[] Points, PauseInterval[] Pauses, bool Archived = false);
