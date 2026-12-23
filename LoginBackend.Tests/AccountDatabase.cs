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
}
