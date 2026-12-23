namespace LoginBackend.service;

public sealed class AuthSessionOptions
{
    public const string Section = "Sessions";

    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromDays(30);

    public TimeSpan AbsoluteSessionLifetime { get; set; } = TimeSpan.FromDays(90);
}
