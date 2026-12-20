using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace EMailCP.Core.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityUserContext<AppUser, Guid>(options)
{
    public DbSet<MailAccount> MailAccounts => Set<MailAccount>();
    public DbSet<CachedMessage> Messages => Set<CachedMessage>();
    public DbSet<SentMailLog> SentMail => Set<SentMailLog>();
    public DbSet<ExternalLogin> ExternalLogins => Set<ExternalLogin>();
    public DbSet<ChangeLog> Changes => Set<ChangeLog>();
    public DbSet<DavAccount> DavAccounts => Set<DavAccount>();
    public DbSet<DavCollection> DavCollections => Set<DavCollection>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        base.ConfigureConventions(configurationBuilder);

        // SQLite returns DateTimes without a kind. Everything in this database is UTC, so say so.
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcConverter>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        base.OnModelCreating(builder);
        builder.UseOpenIddict();

        builder.Entity<MailAccount>(e =>
        {
            e.HasOne(a => a.User).WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => a.UserId);
            e.HasIndex(a => new { a.IsEnabled, a.NextCheckUtc });
            e.Property(a => a.DisplayName).HasMaxLength(100);
            e.Property(a => a.EmailAddress).HasMaxLength(254);
            e.Property(a => a.IncomingHost).HasMaxLength(253);
            e.Property(a => a.SmtpHost).HasMaxLength(253);
            e.Property(a => a.IncomingUsername).HasMaxLength(254);
            e.Property(a => a.SmtpUsername).HasMaxLength(254);
            e.Property(a => a.Folders).HasMaxLength(1000);
            e.Property(a => a.DraftsFolder).HasMaxLength(200);
            e.Property(a => a.SentFolder).HasMaxLength(200);
            e.Property(a => a.AllowedRecipients).HasMaxLength(4000);
            e.Property(a => a.LastError).HasMaxLength(500);
        });

        builder.Entity<CachedMessage>(e =>
        {
            e.HasOne(m => m.MailAccount).WithMany(a => a.Messages)
                .HasForeignKey(m => m.MailAccountId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => new { m.MailAccountId, m.Folder, m.RemoteId }).IsUnique();
            e.HasIndex(m => new { m.MailAccountId, m.ReceivedUtc });
        });

        builder.Entity<SentMailLog>(e =>
        {
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.UserId, s.CreatedUtc });
            e.HasIndex(s => new { s.MailAccountId, s.CreatedUtc });
        });

        builder.Entity<ExternalLogin>(e =>
        {
            e.HasOne(l => l.User).WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(l => new { l.UserId, l.Provider, l.IsForCalendars, l.EmailAddress }).IsUnique();
        });
        builder.Entity<MailAccount>().HasOne(a => a.Login).WithMany().HasForeignKey(a => a.LoginId).OnDelete(DeleteBehavior.SetNull);
        builder.Entity<DavAccount>().HasOne(a => a.Login).WithMany().HasForeignKey(a => a.LoginId).OnDelete(DeleteBehavior.SetNull);

        builder.Entity<ChangeLog>(e =>
        {
            e.HasOne(c => c.User).WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(c => new { c.UserId, c.CreatedUtc });
            e.HasIndex(c => new { c.AccountId, c.CreatedUtc });
        });

        builder.Entity<DavAccount>(e =>
        {
            e.HasOne(a => a.User).WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => a.UserId);
            e.Property(a => a.DisplayName).HasMaxLength(100);
            e.Property(a => a.ServerUrl).HasMaxLength(1000);
            e.Property(a => a.Username).HasMaxLength(254);
            e.Property(a => a.TimeZone).HasMaxLength(100);
        });

        builder.Entity<DavCollection>(e =>
        {
            e.HasOne(c => c.Account).WithMany(a => a.Collections)
                .HasForeignKey(c => c.DavAccountId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(c => new { c.DavAccountId, c.Url }).IsUnique();
        });
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}
