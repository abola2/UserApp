using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Testcontainers.PostgreSql;
using Xunit;

namespace LoginBackend.Tests;

public sealed class AccountDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgis/postgis:19-3.7")
        .WithPassword(Guid.NewGuid().ToString("N"))
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await _container.StartAsync(timeout.Token);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public static WebApplication BuildTestApplication(
        string connectionString,
        bool fastPasswordHashing = true,
        bool relaxedRateLimits = false,
        Action<WebApplicationBuilder>? configure = null) =>
        Program.BuildApplication(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name
        }, builder =>
        {
            builder.Configuration["ConnectionStrings:DefaultConnection"] = connectionString;
            builder.Configuration["Logging:LogLevel:Default"] = "Warning";
            builder.Configuration["Logging:LogLevel:Microsoft"] = "Warning";
            builder.Configuration["Logging:LogLevel:System"] = "Warning";

            if (fastPasswordHashing)
            {
                builder.Configuration["PasswordHashing:DegreeOfParallelism"] = "1";
                builder.Configuration["PasswordHashing:MemorySizeKb"] = "16";
                builder.Configuration["PasswordHashing:Iterations"] = "1";
            }

            if (relaxedRateLimits)
            {
                builder.Configuration["RateLimiting:GlobalPermitLimit"] = "10000";
                builder.Configuration["RateLimiting:LoginPermitLimit"] = "10000";
            }

            configure?.Invoke(builder);
            builder.WebHost.UseTestServer();
        });
}
