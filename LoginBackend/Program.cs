using System.Threading.RateLimiting;
using LoginBackend.controller;
using LoginBackend.model;
using LoginBackend.service;
using LoginBackend.Utils;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

Program.BuildApplication(new WebApplicationOptions { Args = args }).Run();

public partial class Program
{
    public static WebApplication BuildApplication(WebApplicationOptions options,
        Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(options);
        configure?.Invoke(builder);
        builder.Services.AddControllers();
        builder.Services.AddOptions<ActivityUploadLimits>()
            .BindConfiguration(ActivityUploadLimits.Section)
            .Validate(limits => limits.MaxPoints >= 2 && limits.MaxRequestBytes > 0,
                "ActivityUpload requires MaxPoints >= 2 and a positive MaxRequestBytes.")
            .ValidateOnStart();
        builder.Services.AddScoped<UserService>();
        builder.Services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(SessionAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();

        var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Set ConnectionStrings__DefaultConnection to a PostgreSQL connection string.");

        builder.Services.AddDbContext<UserDatabase>(options =>
            options.UseNpgsql(connectionString, postgres => postgres.UseNetTopologySuite()));

        builder.Services.AddRateLimiter(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: partition => new FixedWindowRateLimiterOptions
                    {
                        AutoReplenishment = true,
                        PermitLimit = 100,
                        QueueLimit = 0,
                        Window = TimeSpan.FromMinutes(1)
                    }));

            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1)
                }));
        });

        var app = builder.Build();

        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
            db.Database.EnsureCreated();
            // EnsureCreated does not update databases provisioned by earlier releases.
            db.Database.ExecuteSqlRaw("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Name" ON "Users" ("Name");""");
            // Legacy plaintext tokens had a user ID prefix followed by a colon.
            db.Database.ExecuteSqlRaw("""DELETE FROM "SessionToken" WHERE strpos("Token", ':') > 0;""");
            ActivitySchema.EnsureCreated(db);
        }

        return app;
    }
}





