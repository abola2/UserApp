using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoginBackend.model;

internal sealed record ActivityMetadata(PauseInterval[]? Pauses = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal string ToJson() => JsonSerializer.Serialize(this, Options);

    internal static ActivityMetadata FromJson(string json) =>
        JsonSerializer.Deserialize<ActivityMetadata>(json, Options) ?? new();
}

public sealed record PauseInterval(
    [property: JsonRequired] long StartElapsedMs,
    [property: JsonRequired] long EndElapsedMs);
