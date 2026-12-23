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
using Xunit;

namespace LoginBackend.Tests;

public sealed class AccountTests(AccountDatabase database) : IClassFixture<AccountDatabase>, IAsyncLifetime
{
    private const string RegisterPath = "/api/register";
    private const string LoginPath = "/api/login/user";
    private const string HelloPath = "/api/login/hello";
    private const string LogoutPath = "/api/login/logout";
    private const string MePath = "/api/me";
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
            (HttpMethod.Get, MePath)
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
    public async Task LoginReplacesAnActiveSessionAndLogoutRevokesTheReplacement()
    {
        await Register();
        var first = await Login();
        await AssertSessionStatus(HelloPath, first, HttpStatusCode.OK);

        var second = await Login();
        Assert.NotEqual(first, second);
        await AssertSessionStatus(HelloPath, first, HttpStatusCode.Unauthorized);
        await AssertSessionStatus(HelloPath, second, HttpStatusCode.OK);
        await AssertSessionStatus(LogoutPath, second, HttpStatusCode.NoContent);
        await AssertSessionStatus(HelloPath, second, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task LoginAndLogoutDoNotInvalidateAnotherAccountsSession()
    {
        var otherName = $"{_name}-other";
        await Register();
        await Register(otherName);
        var first = await Login();
        var other = await Login(otherName);
        await AssertSessionStatus(HelloPath, other, HttpStatusCode.OK);

        var replacement = await Login();
        await AssertSessionStatus(HelloPath, first, HttpStatusCode.Unauthorized);
        await AssertSessionStatus(HelloPath, other, HttpStatusCode.OK);

        await AssertSessionStatus(LogoutPath, replacement, HttpStatusCode.NoContent);
        await AssertSessionStatus(HelloPath, replacement, HttpStatusCode.Unauthorized);
        await AssertSessionStatus(HelloPath, other, HttpStatusCode.OK);
    }

    [Fact]
    public async Task FailedLoginDoesNotChangeTheActiveSession()
    {
        await Register();
        var token = await Login();
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();

        Task<SessionToken> ReadSession() => db.Users.AsNoTracking().Where(user => user.Name == _name)
            .Select(user => user.SessionToken!).SingleAsync();

        var before = await ReadSession();
        using var rejected = await PostCredentials(LoginPath, _name, "wrong password");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal("Wrong username or password", await rejected.Content.ReadAsStringAsync());
        var after = await ReadSession();
        Assert.Equal(tokenHash, after.TokenHash);
        Assert.Equal(before.SessionTokenId, after.SessionTokenId);
        Assert.Equal(before.ExpirationDate, after.ExpirationDate);
        await AssertSessionStatus(HelloPath, token, HttpStatusCode.OK);
    }

    [Fact]
    public async Task SessionIsStoredHashedAndRejectedAfterExpiration()
    {
        await Register();
        var beforeLogin = DateTimeOffset.UtcNow;
        var token = await Login();
        var afterLogin = DateTimeOffset.UtcNow;
        await AssertSessionStatus(HelloPath, token, HttpStatusCode.OK);

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
        var user = await db.Users.Include(user => user.SessionToken).SingleAsync(user => user.Name == _name);
        var session = Assert.IsType<SessionToken>(user.SessionToken);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), session.TokenHash);
        Assert.InRange(session.ExpirationDate, beforeLogin.AddHours(12).AddSeconds(-1), afterLogin.AddHours(12));

        session.ExpirationDate = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        await AssertSessionStatus(HelloPath, token, HttpStatusCode.Unauthorized);
        await AssertSessionStatus(LogoutPath, token, HttpStatusCode.Unauthorized);
        using var expiredMe = await SendAuthenticated(HttpMethod.Get, MePath, token);
        Assert.Equal(HttpStatusCode.Unauthorized, expiredMe.StatusCode);
    }

    [Fact]
    public async Task MeReturnsStableIdentityForAuthenticatedAccount()
    {
        using var registerResponse = await PostCredentials(RegisterPath, _name, Password);
        Assert.Equal(HttpStatusCode.Created, registerResponse.StatusCode);
        var registered = await registerResponse.Content.ReadFromJsonAsync<JsonElement>();
        var registeredId = registered.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(registeredId));

        var firstToken = await Login();
        using (var firstMe = await SendAuthenticated(HttpMethod.Get, MePath, firstToken))
        {
            Assert.Equal(HttpStatusCode.OK, firstMe.StatusCode);
            Assert.True(firstMe.Headers.CacheControl?.NoStore);
            var identity = await firstMe.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(new[] { "id", "name" }, identity.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(registeredId, identity.GetProperty("id").GetString());
            Assert.Equal(_name, identity.GetProperty("name").GetString());
        }

        // Re-login returns the same stable ID and invalidates the previous token.
        var secondToken = await Login();
        using (var staleMe = await SendAuthenticated(HttpMethod.Get, MePath, firstToken))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, staleMe.StatusCode);
        }
        using (var secondMe = await SendAuthenticated(HttpMethod.Get, MePath, secondToken))
        {
            Assert.Equal(HttpStatusCode.OK, secondMe.StatusCode);
            var identity = await secondMe.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(registeredId, identity.GetProperty("id").GetString());
            Assert.Equal(_name, identity.GetProperty("name").GetString());
        }

        // Another account gets its own distinct identity.
        var otherName = $"{_name}-other";
        await Register(otherName);
        var otherToken = await Login(otherName);
        using (var otherMe = await SendAuthenticated(HttpMethod.Get, MePath, otherToken))
        {
            Assert.Equal(HttpStatusCode.OK, otherMe.StatusCode);
            var identity = await otherMe.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(otherName, identity.GetProperty("name").GetString());
            Assert.NotEqual(registeredId, identity.GetProperty("id").GetString());
        }

        await AssertSessionStatus(LogoutPath, secondToken, HttpStatusCode.NoContent);
        using var revokedMe = await SendAuthenticated(HttpMethod.Get, MePath, secondToken);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedMe.StatusCode);
    }

    private Task<HttpResponseMessage> PostCredentials(string path, string name, string password) =>
        _client.PostAsJsonAsync(path, new { name, password });

    private async Task Register(string? name = null)
    {
        using var response = await PostCredentials(RegisterPath, name ?? _name, Password);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<string> Login(string? name = null)
    {
        using var response = await PostCredentials(LoginPath, name ?? _name, Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var token = response.Content.Headers.ContentType?.MediaType == "application/json"
            ? await response.Content.ReadFromJsonAsync<string>()
            : await response.Content.ReadAsStringAsync();
        Assert.NotNull(token);
        Assert.Matches(@"\A[0-9A-Fa-f]{64}\z", token);
        return token;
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

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
    }
}
