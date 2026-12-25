using Microsoft.EntityFrameworkCore;
using TaskFlow.Api.Auth;
using TaskFlow.Api.Domain;

namespace TaskFlow.Api.Data;

/// <summary>Idempotent demo seed (config Seed:Enabled, on in Development). Lets a reviewer
/// log in and explore a realistic workspace in under a minute — see README demo scenario.</summary>
public static class SeedData
{
    public const string DemoEmail = "demo@taskflow.dev";
    public const string DemoPassword = "Demo123!";
    public const string MemberEmail = "priya@taskflow.dev";

    public static async Task SeedAsync(AppDbContext db)
    {
        if (await db.Users.AnyAsync(u => u.Email == DemoEmail)) return;

        var demo = new User { Name = "Demo Admin", Email = DemoEmail, PasswordHash = PasswordHasher.Hash(DemoPassword) };
        var priya = new User { Name = "Priya Member", Email = MemberEmail, PasswordHash = PasswordHasher.Hash(DemoPassword) };
        var ws = new Workspace { Name = "Acme Product Team", Slug = "acme-product-team", OwnerUserId = demo.Id };
        db.Users.AddRange(demo, priya);
        db.Workspaces.Add(ws);
        db.Memberships.AddRange(
            new Membership { WorkspaceId = ws.Id, UserId = demo.Id, Role = WorkspaceRole.Admin },
            new Membership { WorkspaceId = ws.Id, UserId = priya.Id, Role = WorkspaceRole.Member });

        var launch = new Project { WorkspaceId = ws.Id, Name = "Website Relaunch", Description = "Marketing site v2", CreatedByUserId = demo.Id };
        var mobile = new Project { WorkspaceId = ws.Id, Name = "Mobile App", Description = "iOS + Android MVP", Color = "#059669", CreatedByUserId = demo.Id };
        db.Projects.AddRange(launch, mobile);

        var now = DateTime.UtcNow;
        var tasks = new[]
        {
            new TaskItem { WorkspaceId = ws.Id, ProjectId = launch.Id, Title = "Finalise homepage copy", Status = TaskState.InProgress, Priority = TaskPriority.High, AssigneeUserId = priya.Id, CreatedByUserId = demo.Id, DueAtUtc = now.AddDays(2) },
            new TaskItem { WorkspaceId = ws.Id, ProjectId = launch.Id, Title = "Fix checkout redirect bug", Status = TaskState.Todo, Priority = TaskPriority.Critical, AssigneeUserId = demo.Id, CreatedByUserId = priya.Id, DueAtUtc = now.AddHours(6) },
            new TaskItem { WorkspaceId = ws.Id, ProjectId = launch.Id, Title = "SEO meta tags for blog", Status = TaskState.Done, Priority = TaskPriority.Medium, AssigneeUserId = priya.Id, CreatedByUserId = demo.Id, CompletedAtUtc = now.AddDays(-1) },
            new TaskItem { WorkspaceId = ws.Id, ProjectId = mobile.Id, Title = "Push notification spike", Status = TaskState.InReview, Priority = TaskPriority.Medium, AssigneeUserId = demo.Id, CreatedByUserId = demo.Id, DueAtUtc = now.AddDays(5) },
            new TaskItem { WorkspaceId = ws.Id, ProjectId = mobile.Id, Title = "App store screenshots", Status = TaskState.Blocked, Priority = TaskPriority.Low, CreatedByUserId = priya.Id, DueAtUtc = now.AddDays(-1) },
        };
        db.Tasks.AddRange(tasks);
        db.AuditLogs.Add(new AuditLog { WorkspaceId = ws.Id, ActorUserId = demo.Id, Action = "workspace.created", EntityType = "Workspace", EntityId = ws.Id, Details = "Demo workspace seeded" });
        await db.SaveChangesAsync();
    }
}
