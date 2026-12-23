namespace LoginBackend.service;

public sealed class AccountOptions
{
    public const string Section = "Accounts";

    public bool AllowRegistration { get; set; } = true;
}

public sealed class RateLimitOptions
{
    public const string Section = "RateLimiting";

    public int GlobalPermitLimit { get; set; } = 100;

    public TimeSpan GlobalWindow { get; set; } = TimeSpan.FromMinutes(1);

    public int LoginPermitLimit { get; set; } = 10;

    public TimeSpan LoginWindow { get; set; } = TimeSpan.FromMinutes(1);
}
