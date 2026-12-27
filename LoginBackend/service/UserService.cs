using LoginBackend.model;
using LoginBackend.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LoginBackend.service;

public class UserService(
    UserDatabase database,
    IOptions<AuthSessionOptions> sessionOptions,
    IOptions<PasswordHashingOptions>? passwordHashingOptions = null)
{
    private readonly AuthSessionOptions _options = sessionOptions.Value;
    private readonly PasswordHashingOptions? _passwordOptions = passwordHashingOptions?.Value;

    public async Task<User?> Register(UserRequest request, CancellationToken cancellationToken)
    {
        var salt = PasswordUtil.GenerateSalt(16);
        var user = new User(request.Name, PasswordUtil.HashPassword(request.Password, salt, _passwordOptions), salt);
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
        if (user is null || !PasswordUtil.VerifyPassword(request.Password, user.Hash, user.Password, _passwordOptions))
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
        var now = DateTimeOffset.UtcNow;

        // Atomically consume the token only if it is unconsumed, unrevoked, unexpired, and belongs to an active session.
        var consumed = await database.RefreshTokens
            .Where(rt => rt.Id == lookup.Id
                && rt.ConsumedAt == null
                && rt.RevokedAt == null
                && rt.ExpiresAt > now
                && rt.Session!.RevokedAt == null
                && rt.Session.AbsoluteExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(rt => rt.ConsumedAt, now), cancellationToken);

        if (consumed == 0)
        {
            // Replaying an already-rotated refresh token revokes the whole session (including its active tokens).
            var isReused = await database.RefreshTokens.AsNoTracking()
                .AnyAsync(rt => rt.Id == lookup.Id && rt.ConsumedAt != null, cancellationToken);
            if (isReused)
            {
                await RevokeSessionRows(lookup.SessionId, userId: null, now, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return null;
        }

        var absoluteExpiresAt = await database.UserSessions.AsNoTracking()
            .Where(s => s.Id == lookup.SessionId)
            .Select(s => s.AbsoluteExpiresAt)
            .SingleAsync(cancellationToken);

        var accessToken = SessionUtil.GenerateToken();
        var accessExpiresAt = Cap(now + _options.AccessTokenLifetime, absoluteExpiresAt);
        var nextRefreshValue = SessionUtil.GenerateToken();
        var nextRefreshExpiresAt = Cap(now + _options.RefreshTokenLifetime, absoluteExpiresAt);

        var sessionUpdated = await database.UserSessions
            .Where(s => s.Id == lookup.SessionId
                && s.RevokedAt == null
                && s.AbsoluteExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.AccessTokenHash, SessionUtil.HashToken(accessToken))
                .SetProperty(s => s.AccessTokenExpiresAt, accessExpiresAt)
                .SetProperty(s => s.LastRefreshedAt, now), cancellationToken);
        if (sessionUpdated == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var replacement = new RefreshToken
        {
            Id = Guid.NewGuid(),
            SessionId = lookup.SessionId,
            TokenHash = SessionUtil.HashToken(nextRefreshValue),
            CreatedAt = now,
            ExpiresAt = nextRefreshExpiresAt
        };
        database.RefreshTokens.Add(replacement);
        await database.SaveChangesAsync(cancellationToken);

        await database.RefreshTokens
            .Where(rt => rt.Id == lookup.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(rt => rt.ReplacedByTokenId, replacement.Id), cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return ToAuthTokens(lookup.SessionId, accessToken, accessExpiresAt, nextRefreshValue, nextRefreshExpiresAt, now);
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
        var now = DateTimeOffset.UtcNow;
        var revoked = await RevokeSessionRows(sessionId, userId, now, cancellationToken);
        if (!revoked)
            return false;

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<bool> RevokeSessionRows(
        Guid sessionId, string? userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Update RefreshTokens before UserSessions so Refresh and Revoke acquire row locks in the same table order.
        await database.RefreshTokens
            .Where(rt => rt.SessionId == sessionId
                && rt.RevokedAt == null
                && rt.Session!.RevokedAt == null
                && rt.Session.AbsoluteExpiresAt > now
                && (userId == null || rt.Session.UserId == userId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(rt => rt.RevokedAt, now), cancellationToken);

        var revoked = await database.UserSessions
            .Where(s => s.Id == sessionId
                && s.RevokedAt == null
                && s.AbsoluteExpiresAt > now
                && (userId == null || s.UserId == userId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAt, now), cancellationToken);

        return revoked > 0;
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
