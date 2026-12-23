using LoginBackend.model;
using LoginBackend.Utils;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LoginBackend.service;

public class UserService(UserDatabase database)
{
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

    public async Task<string?> Login(UserRequest request, CancellationToken cancellationToken)
    {
        var user = await database.Users.Include(u => u.SessionToken)
            .SingleOrDefaultAsync(u => u.Name == request.Name, cancellationToken);
        if (user is null || !PasswordUtil.VerifyPassword(request.Password, user.Hash, user.Password))
        {
            return null;
        }

        var token = SessionUtil.GenerateToken();
        user.SessionToken ??= new SessionToken();
        user.SessionToken.TokenHash = SessionUtil.HashToken(token);
        user.SessionToken.ExpirationDate = DateTimeOffset.UtcNow.AddHours(12);
        await database.SaveChangesAsync(cancellationToken);
        return token;
    }

    public Task<AccountIdentity?> FindSessionIdentity(string tokenHash, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return database.Users.Where(user => user.SessionToken != null
            && user.SessionToken.TokenHash == tokenHash
            && user.SessionToken.ExpirationDate > now
            && user.Uuid != null)
            .Select(user => new AccountIdentity(user.Uuid!, user.Name))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<int> Logout(string tokenHash, CancellationToken cancellationToken) =>
        database.SessionTokens.Where(session => session.TokenHash == tokenHash)
            .ExecuteDeleteAsync(cancellationToken);
}
