namespace LoginBackend.controller;

public sealed class ActivityUploadLimits
{
    public const string Section = "ActivityUpload";
    public int MaxPoints { get; set; } = 100_000;
    public long MaxRequestBytes { get; set; } = 16 * 1024 * 1024;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class ActivityUploadAttribute : Attribute;
