using System.ComponentModel.DataAnnotations;

namespace LoginBackend.model;

public sealed class LoginRequest(string name, string password) : UserRequest(name, password)
{
    [StringLength(100)]
    public string? DeviceName { get; set; }
}

public sealed class RefreshRequest
{
    [Required, StringLength(256)]
    public string RefreshToken { get; set; } = null!;
}

public sealed record AuthTokens(
    string AccessToken,
    string TokenType,
    int ExpiresIn,
    DateTimeOffset ExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshExpiresAt,
    Guid SessionId);

public sealed record SessionSummary(
    Guid Id,
    string? DeviceName,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastRefreshedAt,
    DateTimeOffset ExpiresAt,
    bool Current);

public sealed record AuthenticatedSession(Guid SessionId, AccountIdentity Account);
