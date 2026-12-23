using NetTopologySuite.Geometries;

namespace LoginBackend.model;

public sealed class Activity
{
    public long Key { get; private set; }
    public required string OwnerId { get; init; }
    public Guid Id { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public long DurationMs { get; init; }
    public bool Archived { get; init; }
    public string MetadataJson { get; init; } = "{}";
    public List<ActivityPoint> Points { get; init; } = [];
}

public sealed class ActivityPoint
{
    public long ActivityId { get; private set; }
    public int SampleIndex { get; init; }
    public long ElapsedMs { get; init; }
    public required Point Position { get; init; }
}

public sealed class ActivityDeletion
{
    public required string OwnerId { get; init; }
    public Guid Id { get; init; }
    public DateTimeOffset DeletedAt { get; init; }
}
