using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using SyncedNotes.Data;

namespace SyncedNotes.Infrastructure;

/// <summary>
/// Metrics and health checks for a monitoring system such as Prometheus, on a port of their own.
/// <list type="bullet">
/// <item><c>/metrics</c>: requests, outgoing calls and the .NET runtime, in Prometheus's format</item>
/// <item><c>/health</c>: whether the app can do its work, which needs the database</item>
/// <item><c>/alive</c>: whether the app answers at all</item>
/// </list>
/// Off unless <c>Monitoring:Port</c> is set. The app has to listen on that port as well (<c>ASPNETCORE_HTTP_PORTS</c>),
/// and nothing but the monitoring system should be able to reach it: there is no sign-in. The port serves nothing else,
/// and the app's other ports never serve these. No metric names a person or a note.
/// </summary>
public static class Monitoring
{
    public const string PortKey = "Monitoring:Port";

    public static void AddMonitoring(this WebApplicationBuilder builder)
    {
        if (builder.Configuration.GetValue<int?>(PortKey) is not { } port) return;

        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation()
            .AddMeter("Microsoft.EntityFrameworkCore")
            .AddPrometheusExporter());
        builder.Services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database", timeout: TimeSpan.FromSeconds(4));
        // A startup filter runs before everything in Program.cs, so no redirect, honey trap or sign-in gets in the way.
        builder.Services.AddTransient<IStartupFilter>(_ => new MonitoringPort(port));
    }

    private sealed class MonitoringPort(int port) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // The port of the connection, not the one in the Host header, which a visitor can choose.
            app.MapWhen(context => context.Connection.LocalPort == port, monitoring =>
            {
                monitoring.Use((context, nextMiddleware) =>
                {
                    // The monitoring system's own requests would only blur the figures about visitors.
                    if (context.Features.Get<IHttpMetricsTagsFeature>() is { } metrics) metrics.MetricsDisabled = true;
                    return nextMiddleware(context);
                });
                monitoring.UseOpenTelemetryPrometheusScrapingEndpoint("/metrics");
                monitoring.UseHealthChecks("/health");
                monitoring.UseHealthChecks("/alive", new HealthCheckOptions { Predicate = _ => false });
                monitoring.Run(context =>
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                });
            });
            next(app);
        };
    }

    private sealed class DatabaseHealthCheck(AppDbContext db) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            await db.Database.CanConnectAsync(cancellationToken)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("The database cannot be reached.");
    }
}
