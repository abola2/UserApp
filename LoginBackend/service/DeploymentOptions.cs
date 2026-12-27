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

public sealed class PasswordHashingOptions
{
    public const string Section = "PasswordHashing";

    public int DegreeOfParallelism { get; set; } = 8;

    public int MemorySizeKb { get; set; } = 65_536;

    public int Iterations { get; set; } = 4;
}
