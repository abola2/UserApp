using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LoginBackend.model;

[Table("UserSessions")]
public sealed class UserSession
{
    public Guid Id { get; set; }

    public string UserId { get; set; } = null!;

    public User? User { get; set; }

    [MaxLength(64)]
    public string AccessTokenHash { get; set; } = null!;

    public DateTimeOffset AccessTokenExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastRefreshedAt { get; set; }

    public DateTimeOffset AbsoluteExpiresAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    [MaxLength(100)]
    public string? DeviceName { get; set; }

    public ICollection<RefreshToken> RefreshTokens { get; set; } = [];
}

[Table("RefreshTokens")]
public sealed class RefreshToken
{
    public Guid Id { get; set; }

    public Guid SessionId { get; set; }

    public UserSession? Session { get; set; }

    [MaxLength(64)]
    public string TokenHash { get; set; } = null!;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }

    public Guid? ReplacedByTokenId { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
}
