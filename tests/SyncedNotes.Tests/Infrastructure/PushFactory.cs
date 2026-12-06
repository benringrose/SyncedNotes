using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using SyncedNotes.Reminders;

namespace SyncedNotes.Tests.Infrastructure;

/// <summary>A test host whose push requests go to a <see cref="FakePushService"/> and whose clock the tests control.</summary>
public sealed class PushFactory : SyncedNotesFactory
{
    public PushFactory() : this(new FakePushService(), new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero)))
    {
    }

    private PushFactory(FakePushService push, FakeTimeProvider clock) : base(push.Options(clock))
    {
        Push = push;
        FakeClock = clock;
    }

    public FakePushService Push { get; }

    public FakeTimeProvider FakeClock { get; }

    public long Now => FakeClock.GetUtcNow().ToUnixTimeMilliseconds();

    public ReminderService Reminders => Services.GetRequiredService<ReminderService>();

    /// <summary>Registers <paramref name="browser"/> for notifications on <paramref name="user"/>'s account.</summary>
    public async Task<Guid> SubscribeAsync(TestUser user, FakeBrowser browser, string name = "Test browser")
    {
        var response = await CreateClientFor(user).PostJsonAsync("/api/push/subscriptions", browser.Subscription(name));
        return Guid.Parse((await response.ReadJsonAsync()).Str("id"));
    }
}
