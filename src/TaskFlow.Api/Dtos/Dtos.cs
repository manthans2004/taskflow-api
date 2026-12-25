using System.ComponentModel.DataAnnotations;
using TaskFlow.Api.Domain;

namespace TaskFlow.Api.Dtos;

// ---- Auth ----
public record RegisterRequest(
    [Required, StringLength(100, MinimumLength = 2)] string Name,
    [Required, EmailAddress, StringLength(254)] string Email,
    [Required, StringLength(128, MinimumLength = 8)] string Password,
    [StringLength(100)] string? WorkspaceName);

public record LoginRequest(
    [Required, EmailAddress] string Email,
    [Required] string Password);

public record AuthResponse(string Token, DateTime ExpiresAtUtc, UserDto User, WorkspaceDto DefaultWorkspace);
public record UserDto(Guid Id, string Name, string Email);
public record WorkspaceDto(Guid Id, string Name, string Slug, string YourRole, DateTime CreatedAtUtc);

// ---- Workspaces / members ----
public record CreateWorkspaceRequest([Required, StringLength(100, MinimumLength = 2)] string Name);
public record AddMemberRequest([Required, EmailAddress] string Email,
    [RegularExpression("Admin|Member")] string Role = "Member");
public record MemberDto(Guid UserId, string Name, string Email, string Role, DateTime JoinedAtUtc);
public record WorkspaceStatsDto(Guid WorkspaceId, int Projects, int Tasks, int OpenTasks,
    int OverdueTasks, int DoneTasks, int Members, DateTime ComputedAtUtc);

// ---- Projects ----
public record CreateProjectRequest(
    [Required, StringLength(120, MinimumLength = 2)] string Name,
    [StringLength(2000)] string? Description,
    [RegularExpression("^#[0-9A-Fa-f]{6}$")] string? Color);
public record UpdateProjectRequest(
    [Required, StringLength(120, MinimumLength = 2)] string Name,
    [StringLength(2000)] string? Description,
    [RegularExpression("^#[0-9A-Fa-f]{6}$")] string? Color,
    [Required] int Version);
public record ProjectDto(Guid Id, Guid WorkspaceId, string Name, string? Description, string Color,
    int TaskCount, int OpenTaskCount, int Version, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

// ---- Tasks ----
public record CreateTaskRequest(
    [Required] Guid ProjectId,
    [Required, StringLength(200, MinimumLength = 2)] string Title,
    [StringLength(5000)] string? Description,
    [RegularExpression("Todo|InProgress|InReview|Done|Blocked")] string? Status,
    [RegularExpression("Low|Medium|High|Critical")] string? Priority,
    Guid? AssigneeUserId,
    DateTime? DueAtUtc);

public record UpdateTaskRequest(
    [Required, StringLength(200, MinimumLength = 2)] string Title,
    [StringLength(5000)] string? Description,
    [RegularExpression("Todo|InProgress|InReview|Done|Blocked")] string? Status,
    [RegularExpression("Low|Medium|High|Critical")] string? Priority,
    Guid? AssigneeUserId,
    DateTime? DueAtUtc,
    [Required] int Version); // optimistic concurrency: must match current row version

public record TaskDto(Guid Id, Guid WorkspaceId, Guid ProjectId, string Title, string? Description,
    string Status, string Priority, Guid? AssigneeUserId, Guid CreatedByUserId,
    DateTime? DueAtUtc, DateTime? CompletedAtUtc, int Version,
    DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

public record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount, int TotalPages);

// ---- Audit / webhooks / reminders ----
public record AuditDto(Guid Id, Guid ActorUserId, string Action, string EntityType,
    Guid EntityId, string? Details, DateTime CreatedAtUtc);
public record CreateWebhookRequest(
    [Required, Url, StringLength(500)] string Url,
    [StringLength(500)] string? Events);
public record WebhookDto(Guid Id, string Url, string Events, bool IsActive, DateTime CreatedAtUtc);
public record WebhookDeliveryDto(Guid Id, Guid SubscriptionId, string EventType, string Status,
    int Attempts, DateTime CreatedAtUtc);
public record ReminderDto(Guid Id, Guid TaskId, Guid? ForUserId, string Message, string Channel, DateTime CreatedAtUtc);

public static class Mapping
{
    public static UserDto ToDto(this User u) => new(u.Id, u.Name, u.Email);
    public static WorkspaceDto ToDto(this Workspace w, WorkspaceRole role) =>
        new(w.Id, w.Name, w.Slug, role.ToString(), w.CreatedAtUtc);
    public static TaskDto ToDto(this TaskItem t) => new(t.Id, t.WorkspaceId, t.ProjectId, t.Title,
        t.Description, t.Status.ToString(), t.Priority.ToString(), t.AssigneeUserId,
        t.CreatedByUserId, t.DueAtUtc, t.CompletedAtUtc, t.Version, t.CreatedAtUtc, t.UpdatedAtUtc);
    public static AuditDto ToDto(this AuditLog a) => new(a.Id, a.ActorUserId, a.Action,
        a.EntityType, a.EntityId, a.Details, a.CreatedAtUtc);

    public static string Slugify(string name)
    {
        var slug = new string(name.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        return slug.Trim('-') is { Length: > 0 } s ? s : "workspace";
    }
}
