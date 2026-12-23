using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LoginBackend.model;
using LoginBackend.Utils;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LoginBackend.Tests;

public sealed class AccountTests(AccountDatabase database) : IClassFixture<AccountDatabase>, IAsyncLifetime
{
    private const string RegisterPath = "/api/register";
    private const string LoginPath = "/api/login/user";
    private const string RefreshPath = "/api/login/refresh";
    private const string HelloPath = "/api/login/hello";
    private const string LogoutPath = "/api/login/logout";
    private const string MePath = "/api/me";
    private const string SessionsPath = "/api/sessions";
    private const string Password = "an account test password";

    // xUnit creates a fresh host (and rate limiter) for each test.
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly string _name = $"account-test-{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        _app = Program.BuildApplication(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name
        }, builder =>
        {
            builder.Configuration["ConnectionStrings:DefaultConnection"] = database.ConnectionString;
            builder.WebHost.UseTestServer();
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    [Fact]
    public async Task RegistrationReturnsPublicFieldsAndDuplicateDoesNotReplaceCredentials()
    {
        using var response = await PostCredentials(RegisterPath, _name, Password);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var account = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new[] { "id", "name" }, account.EnumerateObject().Select(p => p.Name).Order());
        Assert.False(string.IsNullOrWhiteSpace(account.GetProperty("id").GetString()));
        Assert.Equal(_name, account.GetProperty("name").GetString());

        using var duplicate = await PostCredentials(RegisterPath, _name, "different password");
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        await Login();
    }

    [Fact]
    public async Task RegistrationStoresSaltedPasswordHashes()
    {
        await Register();
        var otherName = $"{_name}-other";
        using var response = await PostCredentials(RegisterPath, otherName, Password);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
        var first = await db.Users.SingleAsync(user => user.Name == _name);
        var second = await db.Users.SingleAsync(user => user.Name == otherName);

        // The legacy model calls the salt "Hash" and the password hash "Password".
        foreach (var user in new[] { first, second })
        {
            Assert.False(user.Password.SequenceEqual(Encoding.UTF8.GetBytes(Password)));
            Assert.Equal(PasswordUtil.HashPassword(Password, user.Hash), user.Password);
        }

        Assert.False(first.Hash.SequenceEqual(second.Hash));
        Assert.False(first.Password.SequenceEqual(second.Password));
    }

    [Theory]
    [InlineData(RegisterPath)]
    [InlineData(LoginPath)]
    public async Task CredentialsAreValidated(string path)
    {
        using var missingPassword = await _client.PostAsJsonAsync(path, new { name = _name });
        Assert.Equal(HttpStatusCode.BadRequest, missingPassword.StatusCode);
        using var longName = await PostCredentials(path, new string('x', 101), Password);
        Assert.Equal(HttpStatusCode.BadRequest, longName.StatusCode);
    }

    [Fact]
    public async Task DeviceNameAndRefreshRequestAreValidated()
    {
        using var longDevice = await _client.PostAsJsonAsync(LoginPath,
            new { name = _name, password = Password, deviceName = new string('d', 101) });
        Assert.Equal(HttpStatusCode.BadRequest, longDevice.StatusCode);

        using var missingRefresh = await _client.PostAsJsonAsync(RefreshPath, new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingRefresh.StatusCode);
        using var emptyRefresh = await _client.PostAsJsonAsync(RefreshPath, new { refreshToken = "" });
        Assert.Equal(HttpStatusCode.BadRequest, emptyRefresh.StatusCode);
    }

    [Fact]
    public async Task WrongPasswordAndUnknownAccountReturnTheSameUnauthorizedResponse()
    {
        await Register();
        using var wrong = await PostCredentials(LoginPath, _name, "wrong password");
        using var unknown = await PostCredentials(LoginPath, $"{_name}-unknown", Password);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RepeatedLoginAttemptsAreRateLimited()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var rejected = await PostCredentials(LoginPath, _name, Password);
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        }

        using var limited = await PostCredentials(LoginPath, _name, Password);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task ForwardedHeadersPartitionRateLimitsForTrustedProxyAndIgnoreUntrustedSpoofing()
    {
        var server = _app.GetTestServer();
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { name = _name, password = Password }));

        async Task<int> PostLoginFrom(IPAddress remoteIp, string forwardedFor)
        {
            var context = await server.SendAsync(ctx =>
            {
                ctx.Connection.RemoteIpAddress = remoteIp;
                ctx.Request.Method = "POST";
                ctx.Request.Path = LoginPath;
                ctx.Request.ContentType = "application/json";
                ctx.Request.Headers["X-Forwarded-For"] = forwardedFor;
                ctx.Request.Body = new MemoryStream(body);
            });
            return context.Response.StatusCode;
        }

        // Loopback is a trusted proxy by default: client A is rate-limited without blocking client B.
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal(401, await PostLoginFrom(IPAddress.Loopback, "203.0.113.10"));

        Assert.Equal(429, await PostLoginFrom(IPAddress.Loopback, "203.0.113.10"));
        Assert.Equal(401, await PostLoginFrom(IPAddress.Loopback, "203.0.113.20"));

        // An untrusted remote IP cannot spoof X-Forwarded-For to bypass the rate limit.
        var untrusted = IPAddress.Parse("198.51.100.5");
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal(401, await PostLoginFrom(untrusted, $"203.0.113.{100 + attempt}"));

        Assert.Equal(429, await PostLoginFrom(untrusted, "203.0.113.200"));
    }

    [Fact]
    public async Task RegistrationCanBeDisabledByConfiguration()
    {
        await Register();
        await using var app = Program.BuildApplication(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name
        }, builder =>
        {
            builder.Configuration["ConnectionStrings:DefaultConnection"] = database.ConnectionString;
            builder.Configuration["Accounts:AllowRegistration"] = "false";
            builder.WebHost.UseTestServer();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var blocked = await client.PostAsJsonAsync(RegisterPath, new { name = $"{_name}-blocked", password = Password });
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);

        // Existing accounts can still sign in when registration is disabled.
        using var login = await client.PostAsJsonAsync(LoginPath, new { name = _name, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task RateLimitsAreConfigurable()
    {
        await using var app = Program.BuildApplication(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name
        }, builder =>
        {
            builder.Configuration["ConnectionStrings:DefaultConnection"] = database.ConnectionString;
            builder.Configuration["RateLimiting:LoginPermitLimit"] = "2";
            builder.WebHost.UseTestServer();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var rejected = await client.PostAsJsonAsync(LoginPath, new { name = _name, password = Password });
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        }

        using var limited = await client.PostAsJsonAsync(LoginPath, new { name = _name, password = Password });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic dGVzdA==")]
    [InlineData("Bearer")]
    [InlineData("Bearer unknown-token")]
    public async Task ProtectedRoutesChallengeWithoutAValidBearerToken(string? authorization)
    {
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, HelloPath),
            (HttpMethod.Post, LogoutPath),
            (HttpMethod.Get, MePath),
            (HttpMethod.Get, SessionsPath),
            (HttpMethod.Delete, $"{SessionsPath}/{Guid.NewGuid()}")
        })
        {
            using var request = new HttpRequestMessage(method, path);
            if (authorization is not null)
                request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            using var response = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }
    }

    [Fact]
    public async Task MultipleDeviceSessionsStayActiveIndependentlyAndLogoutRevokesOnlyCurrentSession()
    {
        var otherName = $"{_name}-other";
        await Register();
        await Register(otherName);

        var phone = await Login(deviceName: "  Pixel 9  ");
        var tablet = await Login(deviceName: "   ");
        var otherAccount = await Login(otherName, deviceName: "Laptop");

        Assert.NotEqual(phone.SessionId, tablet.SessionId);
        Assert.NotEqual(phone.AccessToken, tablet.AccessToken);
        Assert.NotEqual(phone.RefreshToken, tablet.RefreshToken);

        await AssertSessionStatus(HelloPath, phone.AccessToken, HttpStatusCode.OK);
        await AssertSessionStatus(HelloPath, tablet.AccessToken, HttpStatusCode.OK);
        await AssertSessionStatus(HelloPath, otherAccount.AccessToken, HttpStatusCode.OK);

        var phoneSessions = await ListSessions(phone.AccessToken);
        Assert.Equal(2, phoneSessions.Length);
        var listedPhone = Assert.Single(phoneSessions, s => s.Id == phone.SessionId);
        var listedTablet = Assert.Single(phoneSessions, s => s.Id == tablet.SessionId);
        Assert.True(listedPhone.Current);
        Assert.Equal("Pixel 9", listedPhone.DeviceName);
        Assert.False(listedTablet.Current);
        Assert.Null(listedTablet.DeviceName);

        // Logging out on one device revokes only that session and its refresh token.
        await AssertSessionStatus(LogoutPath, phone.AccessToken, HttpStatusCode.NoContent);
        await AssertSessionStatus(HelloPath, phone.AccessToken, HttpStatusCode.Unauthorized);
        using (var revokedRefresh = await PostRefresh(phone.RefreshToken))
            Assert.Equal(HttpStatusCode.Unauthorized, revokedRefresh.StatusCode);

        await AssertSessionStatus(HelloPath, tablet.AccessToken, HttpStatusCode.OK);
        await AssertSessionStatus(HelloPath, otherAccount.AccessToken, HttpStatusCode.OK);
        var tabletSessions = await ListSessions(tablet.AccessToken);
        var remaining = Assert.Single(tabletSessions);
        Assert.Equal(tablet.SessionId, remaining.Id);
        Assert.True(remaining.Current);

        var refreshedTablet = await Refresh(tablet.RefreshToken);
        Assert.Equal(tablet.SessionId, refreshedTablet.SessionId);
        await AssertSessionStatus(HelloPath, refreshedTablet.AccessToken, HttpStatusCode.OK);
    }

    [Fact]
    public async Task FailedLoginDoesNotChangeActiveSessions()
    {
        await Register();
        var tokens = await Login();
        var accessHash = Hash(tokens.AccessToken);
        var refreshHash = Hash(tokens.RefreshToken);

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
        var before = await db.UserSessions.AsNoTracking()
            .Include(s => s.RefreshTokens)
            .Where(s => s.User!.Name == _name)
            .SingleAsync();

        using var rejected = await PostCredentials(LoginPath, _name, "wrong password");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal("Wrong username or password", await rejected.Content.ReadAsStringAsync());

        var after = await db.UserSessions.AsNoTracking()
            .Include(s => s.RefreshTokens)
            .Where(s => s.User!.Name == _name)
            .SingleAsync();

        Assert.Equal(before.Id, after.Id);
        Assert.Equal(accessHash, after.AccessTokenHash);
        Assert.Equal(before.AccessTokenExpiresAt, after.AccessTokenExpiresAt);
        Assert.Null(after.RevokedAt);
        var refreshRow = Assert.Single(after.RefreshTokens);
        Assert.Equal(refreshHash, refreshRow.TokenHash);
        Assert.Null(refreshRow.ConsumedAt);
        Assert.Null(refreshRow.RevokedAt);
        await AssertSessionStatus(HelloPath, tokens.AccessToken, HttpStatusCode.OK);
    }

    [Fact]
    public async Task SessionTokensAreStoredHashedAndRejectedAfterExpiration()
    {
        await Register();
        var beforeLogin = DateTimeOffset.UtcNow;
        var tokens = await Login();
        var afterLogin = DateTimeOffset.UtcNow;
        await AssertSessionStatus(HelloPath, tokens.AccessToken, HttpStatusCode.OK);

        Assert.Equal("Bearer", tokens.TokenType);
        Assert.InRange(tokens.ExpiresIn, 898, 900);
        Assert.InRange(tokens.ExpiresAt, beforeLogin.AddMinutes(15).AddSeconds(-1), afterLogin.AddMinutes(15));
        Assert.InRange(tokens.RefreshExpiresAt, beforeLogin.AddDays(30).AddSeconds(-1), afterLogin.AddDays(30));

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
        var session = await db.UserSessions.Include(s => s.RefreshTokens)
            .SingleAsync(s => s.Id == tokens.SessionId);
        Assert.Equal(Hash(tokens.AccessToken), session.AccessTokenHash);
        Assert.InRange(session.AccessTokenExpiresAt, beforeLogin.AddMinutes(15).AddSeconds(-1), afterLogin.AddMinutes(15));
        Assert.InRange(session.AbsoluteExpiresAt, beforeLogin.AddDays(90).AddSeconds(-1), afterLogin.AddDays(90));
        var refreshRow = Assert.Single(session.RefreshTokens);
        Assert.Equal(Hash(tokens.RefreshToken), refreshRow.TokenHash);
        Assert.InRange(refreshRow.ExpiresAt, beforeLogin.AddDays(30).AddSeconds(-1), afterLogin.AddDays(30));

        // Expired access token is rejected on protected routes, but refresh still issues a new access token.
        session.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        await AssertSessionStatus(HelloPath, tokens.AccessToken, HttpStatusCode.Unauthorized);
        await AssertSessionStatus(LogoutPath, tokens.AccessToken, HttpStatusCode.Unauthorized);
        using (var expiredMe = await SendAuthenticated(HttpMethod.Get, MePath, tokens.AccessToken))
            Assert.Equal(HttpStatusCode.Unauthorized, expiredMe.StatusCode);

        var refreshed = await Refresh(tokens.RefreshToken);
        await AssertSessionStatus(HelloPath, refreshed.AccessToken, HttpStatusCode.OK);

        // Expired unconsumed refresh token returns 401 without marking the session as compromised.
        var activeRefresh = await db.RefreshTokens.SingleAsync(rt => rt.TokenHash == Hash(refreshed.RefreshToken));
        activeRefresh.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        using (var expiredRefresh = await PostRefresh(refreshed.RefreshToken))
            Assert.Equal(HttpStatusCode.Unauthorized, expiredRefresh.StatusCode);

        await db.Entry(session).ReloadAsync();
        Assert.Null(session.RevokedAt);
        Assert.Empty(await ListSessions(refreshed.AccessToken));

        // Absolute session expiry rejects both access and refresh tokens even if individual expiries are in the future.
        activeRefresh.ExpiresAt = DateTimeOffset.UtcNow.AddDays(10);
        session.AbsoluteExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        await AssertSessionStatus(HelloPath, refreshed.AccessToken, HttpStatusCode.Unauthorized);
        using (var absoluteExpired = await PostRefresh(refreshed.RefreshToken))
            Assert.Equal(HttpStatusCode.Unauthorized, absoluteExpired.StatusCode);
    }

    [Fact]
    public async Task RefreshRotatesTokensAndDetectsReuseWithoutAffectingOtherDevices()
    {
        await Register();
        var deviceA = await Login(deviceName: "Phone");
        var deviceB = await Login(deviceName: "Laptop");

        var rotated1 = await Refresh(deviceA.RefreshToken);
        Assert.Equal(deviceA.SessionId, rotated1.SessionId);
        Assert.NotEqual(deviceA.AccessToken, rotated1.AccessToken);
        Assert.NotEqual(deviceA.RefreshToken, rotated1.RefreshToken);

        await AssertSessionStatus(HelloPath, deviceA.AccessToken, HttpStatusCode.Unauthorized);
        await AssertSessionStatus(HelloPath, rotated1.AccessToken, HttpStatusCode.OK);

        var rotated2 = await Refresh(rotated1.RefreshToken);
        Assert.Equal(deviceA.SessionId, rotated2.SessionId);
        await AssertSessionStatus(HelloPath, rotated1.AccessToken, HttpStatusCode.Unauthorized);
        await AssertSessionStatus(HelloPath, rotated2.AccessToken, HttpStatusCode.OK);

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
            var r1 = await db.RefreshTokens.AsNoTracking().SingleAsync(rt => rt.TokenHash == Hash(deviceA.RefreshToken));
            var r2 = await db.RefreshTokens.AsNoTracking().SingleAsync(rt => rt.TokenHash == Hash(rotated1.RefreshToken));
            var r3 = await db.RefreshTokens.AsNoTracking().SingleAsync(rt => rt.TokenHash == Hash(rotated2.RefreshToken));
            Assert.NotNull(r1.ConsumedAt);
            Assert.Equal(r2.Id, r1.ReplacedByTokenId);
            Assert.NotNull(r2.ConsumedAt);
            Assert.Equal(r3.Id, r2.ReplacedByTokenId);
            Assert.Null(r3.ConsumedAt);
        }

        // Replaying an earlier refresh token revokes the entire session and matches unknown-token 401 output.
        using var unknown = await PostRefresh("unknown-refresh-token");
        using var replayed = await PostRefresh(deviceA.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await replayed.Content.ReadAsStringAsync());

        await AssertSessionStatus(HelloPath, rotated2.AccessToken, HttpStatusCode.Unauthorized);
        using (var postReuseRefresh = await PostRefresh(rotated2.RefreshToken))
            Assert.Equal(HttpStatusCode.Unauthorized, postReuseRefresh.StatusCode);

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
            var session = await db.UserSessions.AsNoTracking()
                .Include(s => s.RefreshTokens)
                .SingleAsync(s => s.Id == deviceA.SessionId);
            Assert.NotNull(session.RevokedAt);
            Assert.All(session.RefreshTokens, rt => Assert.NotNull(rt.RevokedAt));
        }

        // Other device sessions remain completely unaffected.
        await AssertSessionStatus(HelloPath, deviceB.AccessToken, HttpStatusCode.OK);
        var deviceBRefreshed = await Refresh(deviceB.RefreshToken);
        await AssertSessionStatus(HelloPath, deviceBRefreshed.AccessToken, HttpStatusCode.OK);
    }

    [Fact]
    public async Task RefreshWithExpiredConsumedTokenStillRevokesSession()
    {
        await Register();
        var initial = await Login();
        var rotated = await Refresh(initial.RefreshToken);

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
            var consumed = await db.RefreshTokens.SingleAsync(rt => rt.TokenHash == Hash(initial.RefreshToken));
            consumed.ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1);
            await db.SaveChangesAsync();
        }

        using var replayed = await PostRefresh(initial.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
        await AssertSessionStatus(HelloPath, rotated.AccessToken, HttpStatusCode.Unauthorized);
        using var currentRefresh = await PostRefresh(rotated.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized, currentRefresh.StatusCode);
    }

    [Fact]
    public async Task ConcurrentRefreshRequestsOnlyIssueOneReplacementAndRevokeOnReuse()
    {
        await Register();
        var initial = await Login();

        var responses = await Task.WhenAll(
            PostRefresh(initial.RefreshToken),
            PostRefresh(initial.RefreshToken));
        try
        {
            var winner = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            var loser = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Unauthorized);
            Assert.NotSame(winner, loser);

            var winnerTokens = Assert.IsType<AuthTokens>(await winner.Content.ReadFromJsonAsync<AuthTokens>());
            await AssertSessionStatus(HelloPath, winnerTokens.AccessToken, HttpStatusCode.Unauthorized);
            using var followUp = await PostRefresh(winnerTokens.RefreshToken);
            Assert.Equal(HttpStatusCode.Unauthorized, followUp.StatusCode);
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    [Fact]
    public async Task RefreshIsCappedAtAbsoluteSessionLifetime()
    {
        await Register();
        var initial = await Login();
        var ceiling = DateTimeOffset.UtcNow.AddMinutes(2);

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
            var session = await db.UserSessions.SingleAsync(s => s.Id == initial.SessionId);
            session.AbsoluteExpiresAt = ceiling;
            await db.SaveChangesAsync();
        }

        var refreshed = await Refresh(initial.RefreshToken);
        Assert.True(refreshed.ExpiresAt <= ceiling.AddMilliseconds(1));
        Assert.True(refreshed.RefreshExpiresAt <= ceiling.AddMilliseconds(1));
        Assert.InRange(refreshed.ExpiresIn, 0, 120);
    }

    [Fact]
    public async Task RevokeSessionRemovesOnlyOwnedActiveSession()
    {
        var otherName = $"{_name}-other";
        await Register();
        await Register(otherName);

        var deviceA = await Login(deviceName: "Phone");
        var deviceB = await Login(deviceName: "Tablet");
        var other = await Login(otherName, deviceName: "Laptop");

        using (var crossAccount = await SendAuthenticated(HttpMethod.Delete, $"{SessionsPath}/{other.SessionId}", deviceA.AccessToken))
            Assert.Equal(HttpStatusCode.NotFound, crossAccount.StatusCode);
        using (var missing = await SendAuthenticated(HttpMethod.Delete, $"{SessionsPath}/{Guid.NewGuid()}", deviceA.AccessToken))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await AssertSessionStatus(HelloPath, other.AccessToken, HttpStatusCode.OK);

        using (var revokeB = await SendAuthenticated(HttpMethod.Delete, $"{SessionsPath}/{deviceB.SessionId}", deviceA.AccessToken))
            Assert.Equal(HttpStatusCode.NoContent, revokeB.StatusCode);
        using (var retryRevokeB = await SendAuthenticated(HttpMethod.Delete, $"{SessionsPath}/{deviceB.SessionId}", deviceA.AccessToken))
            Assert.Equal(HttpStatusCode.NotFound, retryRevokeB.StatusCode);

        await AssertSessionStatus(HelloPath, deviceB.AccessToken, HttpStatusCode.Unauthorized);
        using (var refreshB = await PostRefresh(deviceB.RefreshToken))
            Assert.Equal(HttpStatusCode.Unauthorized, refreshB.StatusCode);
        await AssertSessionStatus(HelloPath, deviceA.AccessToken, HttpStatusCode.OK);
    }

    [Fact]
    public async Task MeReturnsStableIdentityForAuthenticatedAccount()
    {
        using var registerResponse = await PostCredentials(RegisterPath, _name, Password);
        Assert.Equal(HttpStatusCode.Created, registerResponse.StatusCode);
        var registered = await registerResponse.Content.ReadFromJsonAsync<JsonElement>();
        var registeredId = registered.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(registeredId));

        var first = await Login();
        using (var firstMe = await SendAuthenticated(HttpMethod.Get, MePath, first.AccessToken))
        {
            Assert.Equal(HttpStatusCode.OK, firstMe.StatusCode);
            Assert.True(firstMe.Headers.CacheControl?.NoStore);
            var identity = await firstMe.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(new[] { "id", "name" }, identity.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(registeredId, identity.GetProperty("id").GetString());
            Assert.Equal(_name, identity.GetProperty("name").GetString());
        }

        // A second device login keeps the first session active and returns the same stable ID.
        var second = await Login();
        using (var firstStillValid = await SendAuthenticated(HttpMethod.Get, MePath, first.AccessToken))
        {
            Assert.Equal(HttpStatusCode.OK, firstStillValid.StatusCode);
        }
        using (var secondMe = await SendAuthenticated(HttpMethod.Get, MePath, second.AccessToken))
        {
            Assert.Equal(HttpStatusCode.OK, secondMe.StatusCode);
            var identity = await secondMe.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(registeredId, identity.GetProperty("id").GetString());
            Assert.Equal(_name, identity.GetProperty("name").GetString());
        }

        // Another account gets its own distinct identity.
        var otherName = $"{_name}-other";
        await Register(otherName);
        var other = await Login(otherName);
        using (var otherMe = await SendAuthenticated(HttpMethod.Get, MePath, other.AccessToken))
        {
            Assert.Equal(HttpStatusCode.OK, otherMe.StatusCode);
            var identity = await otherMe.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(otherName, identity.GetProperty("name").GetString());
            Assert.NotEqual(registeredId, identity.GetProperty("id").GetString());
        }

        await AssertSessionStatus(LogoutPath, second.AccessToken, HttpStatusCode.NoContent);
        using var revokedMe = await SendAuthenticated(HttpMethod.Get, MePath, second.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedMe.StatusCode);
        using var firstUnaffected = await SendAuthenticated(HttpMethod.Get, MePath, first.AccessToken);
        Assert.Equal(HttpStatusCode.OK, firstUnaffected.StatusCode);
    }

    [Fact]
    public async Task SessionSchemaUpgradesLegacyDatabaseWithoutDataLoss()
    {
        var tempDbName = $"legacy_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Database = "postgres" };
        var legacyBuilder = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Database = tempDbName };

        await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"""CREATE DATABASE "{tempDbName}";""", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            await using (var legacy = new NpgsqlConnection(legacyBuilder.ConnectionString))
            {
                await legacy.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    CREATE TABLE "Users" (
                        "Uuid" text NOT NULL PRIMARY KEY,
                        "Name" text NOT NULL,
                        "Password" bytea NOT NULL,
                        "Hash" bytea NOT NULL
                    );
                    CREATE TABLE "SessionToken" (
                        "SessionTokenId" text NOT NULL PRIMARY KEY,
                        "Token" text NOT NULL,
                        "Uuid" text NULL REFERENCES "Users" ("Uuid") ON DELETE CASCADE,
                        "ExpirationDate" timestamp with time zone NOT NULL
                    );
                    INSERT INTO "Users" ("Uuid", "Name", "Password", "Hash")
                    VALUES ('legacy-user-1', 'legacy-alice', E'\\x01', E'\\x02');
                    """, legacy);
                await seed.ExecuteNonQueryAsync();
            }

            await using var upgradedApp = Program.BuildApplication(new WebApplicationOptions
            {
                ApplicationName = typeof(Program).Assembly.GetName().Name
            }, builder =>
            {
                builder.Configuration["ConnectionStrings:DefaultConnection"] = legacyBuilder.ConnectionString;
                builder.WebHost.UseTestServer();
            });
            await upgradedApp.StartAsync();

            // Starting a second host against the upgraded database must be idempotent.
            await using var restartedApp = Program.BuildApplication(new WebApplicationOptions
            {
                ApplicationName = typeof(Program).Assembly.GetName().Name
            }, builder =>
            {
                builder.Configuration["ConnectionStrings:DefaultConnection"] = legacyBuilder.ConnectionString;
                builder.WebHost.UseTestServer();
            });
            await restartedApp.StartAsync();

            await using (var scope = restartedApp.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
                Assert.Equal("legacy-alice", await db.Users.Select(u => u.Name).SingleAsync());
                Assert.Empty(await db.UserSessions.ToListAsync());
                Assert.Empty(await db.RefreshTokens.ToListAsync());
            }

            using var client = restartedApp.GetTestClient();
            using var registered = await client.PostAsJsonAsync(RegisterPath, new { name = _name, password = Password });
            Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
            using var login = await client.PostAsJsonAsync(LoginPath, new { name = _name, password = Password, deviceName = "Legacy Test" });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var tokens = Assert.IsType<AuthTokens>(await login.Content.ReadFromJsonAsync<AuthTokens>());
            using var refresh = await client.PostAsJsonAsync(RefreshPath, new { refreshToken = tokens.RefreshToken });
            Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{tempDbName}" WITH (FORCE);""", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private Task<HttpResponseMessage> PostCredentials(string path, string name, string password) =>
        _client.PostAsJsonAsync(path, new { name, password });

    private Task<HttpResponseMessage> PostRefresh(string refreshToken) =>
        _client.PostAsJsonAsync(RefreshPath, new { refreshToken });

    private async Task Register(string? name = null)
    {
        using var response = await PostCredentials(RegisterPath, name ?? _name, Password);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<AuthTokens> Login(string? name = null, string? deviceName = null)
    {
        using var response = await _client.PostAsJsonAsync(LoginPath,
            new { name = name ?? _name, password = Password, deviceName });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var tokens = Assert.IsType<AuthTokens>(await response.Content.ReadFromJsonAsync<AuthTokens>());
        AssertTokens(tokens);
        return tokens;
    }

    private async Task<AuthTokens> Refresh(string refreshToken)
    {
        using var response = await PostRefresh(refreshToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var tokens = Assert.IsType<AuthTokens>(await response.Content.ReadFromJsonAsync<AuthTokens>());
        AssertTokens(tokens);
        return tokens;
    }

    private static void AssertTokens(AuthTokens tokens)
    {
        Assert.Equal("Bearer", tokens.TokenType);
        Assert.NotEqual(Guid.Empty, tokens.SessionId);
        Assert.Matches(@"\A[0-9A-Fa-f]{64}\z", tokens.AccessToken);
        Assert.Matches(@"\A[0-9A-Fa-f]{64}\z", tokens.RefreshToken);
        Assert.NotEqual(tokens.AccessToken, tokens.RefreshToken);
    }

    private async Task<SessionSummary[]> ListSessions(string accessToken)
    {
        using var response = await SendAuthenticated(HttpMethod.Get, SessionsPath, accessToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<SessionSummary[]>(await response.Content.ReadFromJsonAsync<SessionSummary[]>());
    }

    private async Task AssertSessionStatus(string path, string token, HttpStatusCode status)
    {
        using var response = await SendAuthenticated(HttpMethod.Post, path, token);
        Assert.Equal(status, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendAuthenticated(
        HttpMethod method, string path, string token, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
    }
}
