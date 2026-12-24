using Microsoft.AspNetCore.Http;
using SyncedNotes.Tests.Infrastructure;

namespace SyncedNotes.Tests;

/// <summary>Metrics listeners hear every host in the process, so these tests can't share it with others.</summary>
[CollectionDefinition(nameof(MonitoringTests), DisableParallelization = true)]
public class MonitoringTestCollection;

/// <summary>Metrics and health checks on Monitoring:Port, and nowhere else.</summary>
[Collection(nameof(MonitoringTests))]
public class MonitoringTests
{
    private const int Port = 9464;

    private static SyncedNotesFactory Monitored() =>
        new(new FactoryOptions { Settings = { ["Monitoring:Port"] = Port.ToString() } });

    private static async Task<(int Status, string Body)> GetAsync(SyncedNotesFactory factory, int port, string path)
    {
        var context = await factory.Server.SendAsync(context =>
        {
            context.Connection.LocalPort = port;
            context.Request.Method = HttpMethods.Get;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("syncednotes", port);
            context.Request.Path = path;
        });
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Metrics_CountVisitorsRequests_AndNotTheirOwn()
    {
        using var factory = Monitored();
        await GetAsync(factory, 8080, "/healthz");
        await GetAsync(factory, Port, "/health");
        await GetAsync(factory, Port, "/metrics");
        await Task.Delay(400); // The exporter answers from memory for 300 ms.

        var (status, body) = await GetAsync(factory, Port, "/metrics");

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Contains("dotnet_process_cpu_time_seconds_total", body);
        var requests = body.Split('\n').Where(line => line.StartsWith("http_server_request_duration_seconds_count")).ToList();
        Assert.Contains(requests, line => line.Contains("http_route=\"/healthz\""));
        Assert.Single(requests);
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/alive")]
    public async Task HealthChecks_AnswerOnTheMonitoringPort(string path)
    {
        using var factory = Monitored();
        Assert.Equal((StatusCodes.Status200OK, "Healthy"), await GetAsync(factory, Port, path));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/healthz")]
    [InlineData("/Account/Login")]
    [InlineData("/api/sync")]
    public async Task TheMonitoringPort_ServesNothingElse(string path)
    {
        using var factory = Monitored();
        Assert.Equal((StatusCodes.Status404NotFound, ""), await GetAsync(factory, Port, path));
    }

    [Theory]
    [InlineData("/metrics")]
    [InlineData("/health")]
    [InlineData("/alive")]
    public async Task OtherPorts_NeverServeIt(string path)
    {
        using var factory = Monitored();
        Assert.Equal(StatusCodes.Status404NotFound, (await GetAsync(factory, 8080, path)).Status);
    }

    [Fact]
    public async Task ItIsOff_UnlessAPortIsSet()
    {
        using var factory = new SyncedNotesFactory();
        Assert.Equal(StatusCodes.Status404NotFound, (await GetAsync(factory, Port, "/metrics")).Status);
    }
}
