using Microsoft.EntityFrameworkCore;
using TaskFlow.Api.Domain;

namespace TaskFlow.Api.Data;

/// <summary>
/// EF Core model. Runs on SQLite for zero-setup local dev; the model deliberately avoids
/// SQLite-only types/features (Guid keys, string enums, int concurrency tokens) so the same
/// model maps to SQL Server by swapping the provider + connection string.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<ReminderDelivery> ReminderDeliveries => Set<ReminderDelivery>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>().HasIndex(u => u.Email).IsUnique();
        b.Entity<Workspace>().HasIndex(w => w.Slug);
        b.Entity<Membership>().HasIndex(m => new { m.WorkspaceId, m.UserId }).IsUnique();
        b.Entity<Membership>().HasOne(m => m.Workspace).WithMany(w => w.Memberships)
            .HasForeignKey(m => m.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Membership>().HasOne(m => m.User).WithMany(u => u.Memberships)
            .HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Membership>().Property(m => m.Role).HasConversion<string>();

        b.Entity<Project>().HasIndex(p => new { p.WorkspaceId, p.IsDeleted });
        b.Entity<Project>().Property(p => p.Version).IsConcurrencyToken();
        b.Entity<Project>().HasQueryFilter(p => !p.IsDeleted); // soft delete: invisible by default

        b.Entity<TaskItem>().HasIndex(t => new { t.WorkspaceId, t.ProjectId, t.Status });
        b.Entity<TaskItem>().HasIndex(t => new { t.WorkspaceId, t.DueAtUtc });
        b.Entity<TaskItem>().HasOne(t => t.Project).WithMany()
            .HasForeignKey(t => t.ProjectId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<TaskItem>().Property(t => t.Status).HasConversion<string>();
        b.Entity<TaskItem>().Property(t => t.Priority).HasConversion<string>();
        b.Entity<TaskItem>().Property(t => t.Version).IsConcurrencyToken();
        b.Entity<TaskItem>().HasQueryFilter(t => !t.IsDeleted);

        b.Entity<Workspace>().HasQueryFilter(w => !w.IsDeleted);
        b.Entity<WebhookSubscription>().HasQueryFilter(w => !w.IsDeleted);

        b.Entity<AuditLog>().HasIndex(a => new { a.WorkspaceId, a.CreatedAtUtc });
        b.Entity<IdempotencyRecord>().HasIndex(i => new { i.WorkspaceId, i.Key }).IsUnique();
        b.Entity<WebhookDelivery>().HasIndex(d => new { d.WorkspaceId, d.CreatedAtUtc });
        b.Entity<ReminderDelivery>().HasIndex(r => new { r.WorkspaceId, r.CreatedAtUtc });
    }
}
