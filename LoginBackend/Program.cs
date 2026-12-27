using System.Net;
using System.Threading.RateLimiting;
using LoginBackend.controller;
using LoginBackend.model;
using LoginBackend.service;
using LoginBackend.Utils;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

Program.BuildApplication(new WebApplicationOptions { Args = args }).Run();

public partial class Program
{
    public static WebApplication BuildApplication(WebApplicationOptions options,
        Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(options);
        configure?.Invoke(builder);
        builder.Services.AddControllers();
        builder.Services.AddRequestDecompression(options =>
        {
            options.DecompressionProviders.Remove("br");
            options.DecompressionProviders.Remove("deflate");
        });
        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.AddOptions<ActivityUploadLimits>()
            .BindConfiguration(ActivityUploadLimits.Section)
            .Validate(limits => limits.MaxPoints >= 2 && limits.MaxRequestBytes > 0,
                "ActivityUpload requires MaxPoints >= 2 and a positive MaxRequestBytes.")
            .ValidateOnStart();
        builder.Services.AddOptions<AuthSessionOptions>()
            .BindConfiguration(AuthSessionOptions.Section)
            .Validate(options => options.AccessTokenLifetime > TimeSpan.Zero
                && options.RefreshTokenLifetime >= options.AccessTokenLifetime
                && options.AbsoluteSessionLifetime >= options.RefreshTokenLifetime,
                "Sessions requires positive lifetimes with AccessTokenLifetime <= RefreshTokenLifetime <= AbsoluteSessionLifetime.")
            .ValidateOnStart();
        builder.Services.AddOptions<AccountOptions>()
            .BindConfiguration(AccountOptions.Section);
        builder.Services.AddOptions<PasswordHashingOptions>()
            .BindConfiguration(PasswordHashingOptions.Section)
            .Validate(options => options.DegreeOfParallelism >= 1
                && options.Iterations >= 1
                && options.MemorySizeKb >= 8 * options.DegreeOfParallelism,
                "PasswordHashing requires positive Iterations and DegreeOfParallelism with MemorySizeKb >= 8 * DegreeOfParallelism.")
            .ValidateOnStart();
        builder.Services.AddOptions<RateLimitOptions>()
            .BindConfiguration(RateLimitOptions.Section)
            .Validate(options => options.GlobalPermitLimit > 0 && options.GlobalWindow > TimeSpan.Zero
                && options.LoginPermitLimit > 0 && options.LoginWindow > TimeSpan.Zero,
                "RateLimiting requires positive permit limits and windows.")
            .ValidateOnStart();
        builder.Services.AddScoped<UserService>();
        builder.Services.AddScoped<ActivityService>();
        builder.Services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(SessionAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            var section = builder.Configuration.GetSection("ForwardedHeaders");
            options.ForwardLimit = section.GetValue<int?>("ForwardLimit") ?? 1;
            foreach (var proxy in section.GetSection("KnownProxies").Get<string[]>() ?? [])
            {
                if (!string.IsNullOrWhiteSpace(proxy))
                    options.KnownProxies.Add(IPAddress.Parse(proxy.Trim()));
            }
            foreach (var network in section.GetSection("KnownNetworks").Get<string[]>() ?? [])
            {
                if (!string.IsNullOrWhiteSpace(network))
                    options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network.Trim()));
            }
        });

        var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Set ConnectionStrings__DefaultConnection to a PostgreSQL connection string.");

        builder.Services.AddDbContext<UserDatabase>(options =>
            options.UseNpgsql(connectionString, postgres => postgres.UseNetTopologySuite()));

        var rateLimits = builder.Configuration.GetSection(RateLimitOptions.Section).Get<RateLimitOptions>() ?? new();
        builder.Services.AddRateLimiter(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: partition => new FixedWindowRateLimiterOptions
                    {
                        AutoReplenishment = true,
                        PermitLimit = rateLimits.GlobalPermitLimit,
                        QueueLimit = 0,
                        Window = rateLimits.GlobalWindow
                    }));

            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimits.LoginPermitLimit,
                    Window = rateLimits.LoginWindow
                }));
        });

        var app = builder.Build();

        app.UseForwardedHeaders();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseWhen(context => context.GetEndpoint()?.Metadata.GetMetadata<ActivityUploadAttribute>() is not null,
            upload =>
            {
                upload.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("Content-Encoding", out var encoding)
                        && !string.Equals(encoding.ToString().Trim(), "gzip", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(encoding.ToString().Trim(), "identity", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                        context.Response.Headers["Accept-Encoding"] = "gzip";
                        return;
                    }

                    // Decompression captures this limit before MVC reads the JSON body.
                    var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                    if (feature is { IsReadOnly: false })
                        feature.MaxRequestBodySize = context.RequestServices.GetRequiredService<IOptions<ActivityUploadLimits>>()
                            .Value.MaxRequestBytes;

                    try
                    {
                        await next(context);
                    }
                    catch (InvalidDataException) when (!context.Response.HasStarted)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    }
                });
                upload.UseRequestDecompression();
            });
        // Only compress activity reads, not responses containing authentication tokens.
        app.UseWhen(context => HttpMethods.IsGet(context.Request.Method)
            && context.Request.Path.StartsWithSegments("/api/activities"),
            download => download.UseResponseCompression());
        app.MapControllers();

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UserDatabase>();
            db.Database.EnsureCreated();
            // EnsureCreated does not update databases provisioned by earlier releases.
            db.Database.ExecuteSqlRaw("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Name" ON "Users" ("Name");""");
            SessionSchema.EnsureCreated(db);
            ActivitySchema.EnsureCreated(db);
        }

        return app;
    }
}





