using System.Net;
using DigitalMenu.Domain;
using DigitalMenu.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DigitalMenu.Api.Hosting;

/// <summary>Reads a real table, so a missing database, login or permission also fails.</summary>
public sealed class DatabaseHealthCheck(MenuDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await db.Set<Restaurant>().IgnoreQueryFilters().AsNoTracking().AnyAsync(cancellationToken);
        return HealthCheckResult.Healthy();
    }
}

public static class Health
{
    public const string Live = "/api/health/live";
    public const string Ready = "/api/health/ready";
    private sealed class HealthMetadata;
    private sealed class LocalOnlyMetadata;

    // An exception or the timeout counts as unhealthy.
    public static void AddMenuHealth(this IServiceCollection services) => services.AddHealthChecks()
        .AddCheck<DatabaseHealthCheck>("database", HealthStatus.Unhealthy, tags: [], timeout: TimeSpan.FromSeconds(3));

    public static void MapMenuHealth(this WebApplication app)
    {
        // Live means the process answers. It must not depend on SQL: restarting .NET does not repair SQL.
        app.MapHealthChecks(Live, new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous().WithMetadata(new HealthMetadata());
        app.MapHealthChecks(Ready).AllowAnonymous().WithMetadata(new HealthMetadata(), new LocalOnlyMetadata());
    }

    /// <summary>Health calls skip authentication, whose session check would query SQL.</summary>
    public static bool IsHealthCheck(this HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<HealthMetadata>() is not null;

    /// <summary>
    /// Readiness costs a query and reveals an outage, so only the deploy script on this machine gets it. The proxy
    /// must block it; this is the second barrier. It recognises a proxied request by its forwarded headers or
    /// public host, so it cannot help if the proxy sends neither.
    /// </summary>
    public static void UseLocalOnlyEndpoints(this WebApplication app, Listeners? listeners)
    {
        if (listeners is null) return;
        app.Use((context, next) => context.GetEndpoint()?.Metadata.GetMetadata<LocalOnlyMetadata>() is null ||
            (context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address) && IsLoopbackHost(context.Request.Host.Host) &&
             !context.Request.Headers.ContainsKey("X-Forwarded-For") && !context.Request.Headers.ContainsKey("X-Original-For"))
                ? next(context)
                : Results.Problem(statusCode: 404, title: "Not found.").ExecuteAsync(context));
    }

    private static bool IsLoopbackHost(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
}
