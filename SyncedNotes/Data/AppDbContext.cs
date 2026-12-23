using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace SyncedNotes.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<AppUser>(options), IDataProtectionKeyContext
{
    public DbSet<Note> Notes => Set<Note>();
    public DbSet<Binder> Binders => Set<Binder>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<NoteShare> NoteShares => Set<NoteShare>();
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();
    public DbSet<UserState> UserStates => Set<UserState>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<BlockedAddress> BlockedAddresses => Set<BlockedAddress>();
    public DbSet<ServerSetting> ServerSettings => Set<ServerSetting>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<AppUser>(e => e.Property(u => u.BlockedReason).HasMaxLength(50));

        builder.Entity<BlockedAddress>(e =>
        {
            e.HasKey(b => b.Address);
            e.Property(b => b.Address).HasMaxLength(50);
            e.Property(b => b.Reason).HasMaxLength(50);
        });

        builder.Entity<Note>(e =>
        {
            e.HasKey(n => n.Id);
            e.Property(n => n.UserId).IsRequired();
            e.Property(n => n.Title).HasMaxLength(NoteLimits.MaxTitleLength);
            e.Property(n => n.Color).HasMaxLength(20);
            e.Property(n => n.Icon).HasMaxLength(NoteLimits.MaxIconLength);
            e.HasIndex(n => new { n.UserId, n.Rev });
            e.HasIndex(n => new { n.UserId, n.BinderId });
            // Only armed reminders are indexed: this is what the reminder service looks for.
            e.HasIndex(n => n.RemindAt).HasFilter("\"RemindAt\" IS NOT NULL AND \"ReminderSentAt\" IS NULL");
            e.HasOne<AppUser>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Binder>(e =>
        {
            e.HasKey(b => b.Id);
            e.Property(b => b.UserId).IsRequired();
            e.Property(b => b.Name).HasMaxLength(NoteLimits.MaxBinderNameLength);
            e.Property(b => b.Color).HasMaxLength(20);
            e.Property(b => b.Icon).HasMaxLength(NoteLimits.MaxIconLength);
            e.HasIndex(b => new { b.UserId, b.Rev });
            e.HasOne<AppUser>().WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Attachment>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.FileName).HasMaxLength(255);
            e.Property(a => a.ContentType).HasMaxLength(100);
            e.HasIndex(a => a.UserId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ApiToken>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Name).HasMaxLength(100);
            e.Property(t => t.TokenHash).HasMaxLength(64);
            e.Property(t => t.Prefix).HasMaxLength(16);
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.UserId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<NoteShare>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.UserId).IsRequired();
            e.Property(s => s.Token).HasMaxLength(64);
            e.HasIndex(s => s.Token).IsUnique();
            e.HasIndex(s => new { s.UserId, s.NoteId });
            e.HasOne<AppUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Note>().WithMany().HasForeignKey(s => s.NoteId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RecoveryCode>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.CodeHash).HasMaxLength(64);
            e.HasIndex(r => r.UserId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PushSubscription>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Endpoint).HasMaxLength(PushLimits.MaxEndpointLength);
            e.Property(p => p.P256dh).HasMaxLength(100);
            e.Property(p => p.Auth).HasMaxLength(50);
            e.Property(p => p.Name).HasMaxLength(100);
            e.Property(p => p.Origin).HasMaxLength(255);
            e.HasIndex(p => p.Endpoint).IsUnique();
            e.HasIndex(p => p.UserId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ServerSetting>(e =>
        {
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(100);
        });

        builder.Entity<UserState>(e =>
        {
            e.HasKey(s => s.UserId);
            e.HasOne<AppUser>().WithOne().HasForeignKey<UserState>(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

public static class NoteLimits
{
    public const int MaxTitleLength = 300;
    public const int MaxContentLength = 2_000_000;
    public const int MaxTags = 30;
    public const int MaxTagLength = 50;
    public const int MaxIconLength = 40;
    public const int MaxBinderNameLength = 60;
    public const int MaxPreferencesLength = 16_384;
    public const int MaxChangesPerPush = 500;

    /// <summary>Latest reminder time accepted (the end of year 9999, the largest a DateTimeOffset holds).</summary>
    public const long MaxRemindAt = 253_402_300_799_999;

    /// <summary>Colours a note or binder may use. Kept in sync with the client palette.</summary>
    public static readonly HashSet<string> Colors =
        ["red", "orange", "yellow", "green", "teal", "blue", "indigo", "purple", "pink", "brown", "gray"];
}

public static class PushLimits
{
    public const int MaxEndpointLength = 2048;
    /// <summary>Devices per account; registering another removes the one used least recently.</summary>
    public const int MaxSubscriptionsPerUser = 20;
}
