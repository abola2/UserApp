using LoginBackend.model;
using LoginBackend.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LoginBackend.service;

public class UserService(UserDatabase database, IOptions<AuthSessionOptions> sessionOptions)
{
    private readonly AuthSessionOptions _options = sessionOptions.Value;

    public async Task<User?> Register(UserRequest request, CancellationToken cancellationToken)
    {
        var salt = PasswordUtil.GenerateSalt(16);
        var user = new User(request.Name, PasswordUtil.HashPassword(request.Password, salt), salt);
        database.Users.Add(user);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return user;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Users_Name" })
        {
            return null;
        }
    }

    public async Task<AuthTokens?> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var user = await database.Users
            .SingleOrDefaultAsync(u => u.Name == request.Name, cancellationToken);
        if (user is null || !PasswordUtil.VerifyPassword(request.Password, user.Hash, user.Password))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var absoluteExpiresAt = now + _options.AbsoluteSessionLifetime;
        var accessToken = SessionUtil.GenerateToken();
        var accessExpiresAt = Cap(now + _options.AccessTokenLifetime, absoluteExpiresAt);
        var refreshTokenValue = SessionUtil.GenerateToken();
        var refreshExpiresAt = Cap(now + _options.RefreshTokenLifetime, absoluteExpiresAt);

        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = user.Uuid!,
            AccessTokenHash = SessionUtil.HashToken(accessToken),
            AccessTokenExpiresAt = accessExpiresAt,
            CreatedAt = now,
            LastRefreshedAt = now,
            AbsoluteExpiresAt = absoluteExpiresAt,
            DeviceName = string.IsNullOrWhiteSpace(request.DeviceName) ? null : request.DeviceName.Trim()
        };
        var refreshToken = new RefreshToken
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            TokenHash = SessionUtil.HashToken(refreshTokenValue),
            CreatedAt = now,
            ExpiresAt = refreshExpiresAt
        };

        database.UserSessions.Add(session);
        database.RefreshTokens.Add(refreshToken);
        await database.SaveChangesAsync(cancellationToken);

        return ToAuthTokens(session.Id, accessToken, accessExpiresAt, refreshTokenValue, refreshExpiresAt, now);
    }

    public async Task<AuthTokens?> Refresh(string refreshTokenValue, CancellationToken cancellationToken)
    {
        var tokenHash = SessionUtil.HashToken(refreshTokenValue);
        var lookup = await database.RefreshTokens.AsNoTracking()
            .Where(rt => rt.TokenHash == tokenHash)
            .Select(rt => new { rt.Id, rt.SessionId })
            .SingleOrDefaultAsync(cancellationToken);
        if (lookup is null)
            return null;

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);

        // Lock the parent session row first so concurrent refreshes, reuse revocation, and logout serialize cleanly.
        var session = await LockSession(lookup.SessionId, cancellationToken);
        if (session is null || session.RevokedAt is not null)
            return null;

        var token = await database.RefreshTokens.SingleAsync(rt => rt.Id == lookup.Id, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        if (token.ConsumedAt is not null)
        {
            // Replaying an already-rotated refresh token revokes the whole session (including its active tokens).
            await RevokeLockedSession(session, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        if (token.RevokedAt is not null || token.ExpiresAt <= now || session.AbsoluteExpiresAt <= now)
            return null;

        var accessToken = SessionUtil.GenerateToken();
        var accessExpiresAt = Cap(now + _options.AccessTokenLifetime, session.AbsoluteExpiresAt);
        var nextRefreshValue = SessionUtil.GenerateToken();
        var nextRefreshExpiresAt = Cap(now + _options.RefreshTokenLifetime, session.AbsoluteExpiresAt);

        var replacement = new RefreshToken
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            TokenHash = SessionUtil.HashToken(nextRefreshValue),
            CreatedAt = now,
            ExpiresAt = nextRefreshExpiresAt
        };

        token.ConsumedAt = now;
        token.ReplacedByTokenId = replacement.Id;
        session.AccessTokenHash = SessionUtil.HashToken(accessToken);
        session.AccessTokenExpiresAt = accessExpiresAt;
        session.LastRefreshedAt = now;

        database.RefreshTokens.Add(replacement);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return ToAuthTokens(session.Id, accessToken, accessExpiresAt, nextRefreshValue, nextRefreshExpiresAt, now);
    }

    public Task<AuthenticatedSession?> FindSession(string accessTokenHash, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return database.UserSessions
            .Where(session => session.AccessTokenHash == accessTokenHash
                && session.RevokedAt == null
                && session.AccessTokenExpiresAt > now
                && session.AbsoluteExpiresAt > now)
            .Select(session => new AuthenticatedSession(
                session.Id,
                new AccountIdentity(session.UserId, session.User!.Name)))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<SessionSummary[]> ListActiveSessions(
        string userId, Guid currentSessionId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return database.UserSessions.AsNoTracking()
            .Where(session => session.UserId == userId
                && session.RevokedAt == null
                && session.AbsoluteExpiresAt > now
                && session.RefreshTokens.Any(rt =>
                    rt.ConsumedAt == null && rt.RevokedAt == null && rt.ExpiresAt > now))
            .OrderByDescending(session => session.LastRefreshedAt)
            .ThenBy(session => session.Id)
            .Select(session => new SessionSummary(
                session.Id,
                session.DeviceName,
                session.CreatedAt,
                session.LastRefreshedAt,
                session.RefreshTokens
                    .Where(rt => rt.ConsumedAt == null && rt.RevokedAt == null && rt.ExpiresAt > now)
                    .Max(rt => rt.ExpiresAt),
                session.Id == currentSessionId))
            .ToArrayAsync(cancellationToken);
    }

    public Task<bool> Logout(Guid sessionId, CancellationToken cancellationToken) =>
        RevokeSession(sessionId, userId: null, cancellationToken);

    public Task<bool> RevokeSession(string userId, Guid sessionId, CancellationToken cancellationToken) =>
        RevokeSession(sessionId, userId, cancellationToken);

    private async Task<bool> RevokeSession(Guid sessionId, string? userId, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var session = await LockSession(sessionId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (session is null
            || session.RevokedAt is not null
            || session.AbsoluteExpiresAt <= now
            || (userId is not null && session.UserId != userId))
        {
            return false;
        }

        await RevokeLockedSession(session, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<UserSession?> LockSession(Guid sessionId, CancellationToken cancellationToken)
    {
        // Materialize with ToListAsync so EF Core does not wrap FOR UPDATE in a subquery.
        var sessions = await database.UserSessions
            .FromSqlInterpolated($"SELECT * FROM \"UserSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE")
            .ToListAsync(cancellationToken);
        return sessions.SingleOrDefault();
    }

    private async Task RevokeLockedSession(UserSession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        session.RevokedAt = now;
        await database.SaveChangesAsync(cancellationToken);
        await database.RefreshTokens
            .Where(rt => rt.SessionId == session.Id && rt.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(rt => rt.RevokedAt, now), cancellationToken);
    }

    private static DateTimeOffset Cap(DateTimeOffset candidate, DateTimeOffset ceiling) =>
        candidate < ceiling ? candidate : ceiling;

    private static AuthTokens ToAuthTokens(
        Guid sessionId,
        string accessToken,
        DateTimeOffset accessExpiresAt,
        string refreshToken,
        DateTimeOffset refreshExpiresAt,
        DateTimeOffset now) =>
        new(
            accessToken,
            SessionAuthenticationHandler.SchemeName,
            (int)Math.Max(0, (accessExpiresAt - now).TotalSeconds),
            accessExpiresAt,
            refreshToken,
            refreshExpiresAt,
            sessionId);
}
