using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wubble.Api.Auth;
using Wubble.Api.Monitoring;
using Wubble.Api.Users;

namespace Wubble.Api.Data;

/// <summary>
/// IdentityUserContext, а не IdentityDbContext: глобальные роли нам не нужны
/// (роли Owner/Editor/Viewer будут внутри Monitor), поэтому таблиц ролей не создаём.
/// IDataProtectionKeyContext — ключи DataProtection живут в PostgreSQL, чтобы ссылки
/// подтверждения email не ломались после перезапуска контейнера.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityUserContext<User, Guid>(options), IDataProtectionKeyContext
{
    public DbSet<Wubble.Api.Monitoring.Monitor> Monitors => Set<Wubble.Api.Monitoring.Monitor>();
    public DbSet<Check> Checks => Set<Check>();
    public DbSet<CheckResult> CheckResults => Set<CheckResult>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<IncidentNotification> IncidentNotifications => Set<IncidentNotification>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<UserAvatar> UserAvatars => Set<UserAvatar>();
    public DbSet<MonitorMember> MonitorMembers => Set<MonitorMember>();
    public DbSet<MonitorInvitation> MonitorInvitations => Set<MonitorInvitation>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
    public DbSet<TelegramAccount> TelegramAccounts => Set<TelegramAccount>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<NotificationPreference>().HasKey(p => new { p.MonitorId, p.UserId });
        builder.Entity<NotificationPreference>().HasOne<Wubble.Api.Monitoring.Monitor>().WithMany().HasForeignKey(p => p.MonitorId);
        builder.Entity<NotificationPreference>().HasOne<User>().WithMany().HasForeignKey(p => p.UserId);
        builder.Entity<TelegramAccount>().HasKey(t => t.UserId);
        builder.Entity<TelegramAccount>().Property(t => t.Username).HasMaxLength(32);
        builder.Entity<TelegramAccount>().HasOne<User>().WithOne().HasForeignKey<TelegramAccount>(t => t.UserId);
        builder.Entity<TelegramAccount>().HasIndex(t => t.LinkHash).IsUnique();
        builder.Entity<TelegramAccount>().HasIndex(t => t.ChatId).IsUnique();
        builder.Entity<UserAvatar>().HasKey(a => a.UserId);
        builder.Entity<MonitorMember>().HasKey(m => new { m.MonitorId, m.UserId });
        builder.Entity<MonitorMember>().HasOne<Wubble.Api.Monitoring.Monitor>().WithMany(m => m.Members).HasForeignKey(m => m.MonitorId);
        builder.Entity<MonitorInvitation>().HasOne<Wubble.Api.Monitoring.Monitor>().WithMany().HasForeignKey(i => i.MonitorId);
        builder.Entity<UserAvatar>().HasOne<User>().WithOne().HasForeignKey<UserAvatar>(a => a.UserId);
        builder.Entity<User>().HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}

internal sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> b)
    {
        b.ToTable("RefreshTokens");
        b.HasKey(t => t.Id);

        b.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
        b.HasIndex(t => t.TokenHash).IsUnique();
        b.HasIndex(t => t.FamilyId);
        b.HasIndex(t => t.UserId);

        // ReplacedById намеренно без внешнего ключа: это просто ссылка для диагностики цепочки.
        b.HasOne(t => t.User)
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
