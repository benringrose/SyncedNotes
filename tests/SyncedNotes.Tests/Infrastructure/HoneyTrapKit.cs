using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MimeKit;
using SyncedNotes.HoneyTraps;

namespace SyncedNotes.Tests.Infrastructure;

/// <summary>
/// A test host with a fake Cloudflare account and mail server, and a clock the tests control. The background worker is
/// off: tests run it themselves with <see cref="RunWorkerAsync"/>.
/// </summary>
public sealed class HoneyTrapHost : IAsyncDisposable
{
    public const string Visitor = "203.0.113.7";

    private HoneyTrapHost(SyncedNotesFactory factory, FakeCloudflare cloudflare, FakeSmtpServer smtp, FakeTimeProvider clock) =>
        (Factory, Cloudflare, Smtp, Clock) = (factory, cloudflare, smtp, clock);

    public SyncedNotesFactory Factory { get; }
    public FakeCloudflare Cloudflare { get; }
    public FakeSmtpServer Smtp { get; }
    public FakeTimeProvider Clock { get; }

    /// <param name="settings">Settings below <c>HoneyTraps:</c>, on top of a working Cloudflare and email setup.</param>
    public static HoneyTrapHost Create(params (string Key, string Value)[] settings)
    {
        var cloudflare = new FakeCloudflare();
        var smtp = new FakeSmtpServer();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var all = new Dictionary<string, string>
        {
            ["HoneyTraps:Email:To"] = "owner@example.com",
            ["HoneyTraps:Email:From"] = "SyncedNotes <notes@example.com>",
            ["HoneyTraps:Email:Host"] = "127.0.0.1",
            ["HoneyTraps:Email:Port"] = smtp.Port.ToString(),
            ["HoneyTraps:Email:Security"] = "None",
            ["HoneyTraps:Cloudflare:AccountId"] = FakeCloudflare.AccountId,
            ["HoneyTraps:Cloudflare:ListId"] = FakeCloudflare.ListId,
            ["HoneyTraps:Cloudflare:ApiToken"] = FakeCloudflare.ApiToken,
        };
        foreach (var (key, value) in settings) all[$"HoneyTraps:{key}"] = value;

        var factory = new SyncedNotesFactory(new FactoryOptions
        {
            Registration = "Open",
            Clock = clock,
            Settings = all,
            ConfigureServices = services => services.AddHttpClient(CloudflareSync.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => cloudflare.CreateHandler()),
        });
        return new HoneyTrapHost(factory, cloudflare, smtp, clock);
    }

    /// <summary>Someone on the internet who isn't signed in.</summary>
    public HttpClient Anonymous(string ip = Visitor) => Factory.CreateAnonymousClient(remoteIp: ip);

    /// <summary>A browser signed in with the real cookie, on a public address.</summary>
    public async Task<HttpClient> SignInAsync(TestUser user, string ip = Visitor)
    {
        var (browser, _) = await Factory.SignInWithRecoveryCodeAsync(user);
        browser.DefaultRequestHeaders.Remove(TestAuth.RemoteIpHeader);
        browser.DefaultRequestHeaders.Add(TestAuth.RemoteIpHeader, ip);
        return browser;
    }

    public Task<TimeSpan> RunWorkerAsync() => Factory.Services.GetRequiredService<HoneyTrapWorker>().RunOnceAsync();

    /// <summary>Runs a command as the server's command line would, and returns what it prints.</summary>
    public async Task<string> CommandAsync(params string[] args)
    {
        var output = new StringWriter();
        Assert.True(await Factory.Services.RunHoneyTrapCommandAsync(args, output));
        return output.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        Smtp.Dispose();
    }
}

/// <summary>The part of Cloudflare's API that manages the items of a Zero Trust list.</summary>
public sealed class FakeCloudflare
{
    public const string AccountId = "699d98642c564d2e855e9661899b7252";
    public const string ListId = "f174e90a-fafe-4643-bbbc-4a0ed4fc8415";
    public const string ApiToken = "test-token";

    /// <summary>What's in the list: value and description.</summary>
    public Dictionary<string, string?> Items { get; } = [];

    public ConcurrentQueue<HttpMethod> Requests { get; } = [];

    /// <summary>When set, every request fails with this status and message.</summary>
    public (HttpStatusCode Status, string Message)? Failure { get; set; }

    public HttpMessageHandler CreateHandler() => new Handler(this);

    private sealed class Handler(FakeCloudflare cloudflare) : HttpMessageHandler
    {
        private static HttpResponseMessage Error(HttpStatusCode status, string message) => new(status)
        {
            Content = Api.JsonBody(new { success = false, errors = new[] { new { code = 1000, message } }, result = (object?)null }),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cloudflare.Requests.Enqueue(request.Method);
            Assert.Equal("api.cloudflare.com", request.RequestUri!.Host);
            Assert.Equal($"Bearer {ApiToken}", request.Headers.Authorization?.ToString());
            if (cloudflare.Failure is { } failure) return Error(failure.Status, failure.Message);

            var list = $"/client/v4/accounts/{AccountId}/gateway/lists/{ListId}";
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == list + "/items")
            {
                var result = cloudflare.Items.Select(i => new { value = i.Key, description = i.Value });
                return new HttpResponseMessage { Content = Api.JsonBody(new { success = true, errors = Array.Empty<object>(), result }) };
            }

            Assert.Equal((HttpMethod.Patch, list), (request.Method, request.RequestUri.AbsolutePath));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var append = body.RootElement.GetProperty("append").EnumerateArray().ToList();
            if (append.Any(i => cloudflare.Items.ContainsKey(i.Str("value")))) return Error(HttpStatusCode.BadRequest, "duplicate entry");
            foreach (var item in append) cloudflare.Items.Add(item.Str("value"), item.Str("description"));
            foreach (var value in body.RootElement.GetProperty("remove").EnumerateArray())
            {
                if (!cloudflare.Items.Remove(value.GetString()!)) return Error(HttpStatusCode.BadRequest, "no such entry");
            }
            return new HttpResponseMessage { Content = Api.JsonBody(new { success = true, errors = Array.Empty<object>(), result = new { id = ListId } }) };
        }
    }
}

/// <summary>A minimal SMTP server without TLS, enough to receive what a real mail client sends.</summary>
public sealed class FakeSmtpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public FakeSmtpServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    public ConcurrentQueue<MimeMessage> Messages { get; } = [];

    public ConcurrentQueue<string> Commands { get; } = [];

    /// <summary>When true, messages are refused.</summary>
    public bool Refuse { get; set; }

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync());
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient connection)
    {
        using var _ = connection;
        var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.Latin1);
        await using var writer = new StreamWriter(stream, Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };
        try
        {
            await writer.WriteLineAsync("220 test ESMTP");
            while (await reader.ReadLineAsync() is { } line)
            {
                Commands.Enqueue(line);
                var verb = line.Split(' ')[0].ToUpperInvariant();
                switch (verb)
                {
                    case "EHLO":
                        await writer.WriteLineAsync("250-test\r\n250 AUTH PLAIN");
                        break;
                    case "AUTH":
                        await writer.WriteLineAsync("235 OK");
                        break;
                    case "MAIL" when Refuse:
                        await writer.WriteLineAsync("451 Try again later");
                        break;
                    case "DATA":
                        await writer.WriteLineAsync("354 Go ahead");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync() is { } text && text != ".")
                        {
                            data.Append(text.StartsWith('.') ? text[1..] : text).Append("\r\n");
                        }
                        Messages.Enqueue(await MimeMessage.LoadAsync(new MemoryStream(Encoding.Latin1.GetBytes(data.ToString()))));
                        await writer.WriteLineAsync("250 Queued");
                        break;
                    case "QUIT":
                        await writer.WriteLineAsync("221 Bye");
                        return;
                    default:
                        await writer.WriteLineAsync("250 OK");
                        break;
                }
            }
        }
        catch (IOException)
        {
            // The client hung up.
        }
    }

    public void Dispose() => _listener.Dispose();
}
