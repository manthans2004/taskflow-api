namespace TaskFlow.Api.Domain;

public enum WorkspaceRole { Admin, Member }
public enum TaskState { Todo, InProgress, InReview, Done, Blocked }
public enum TaskPriority { Low, Medium, High, Critical }

public abstract class SoftDeletable
{
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAtUtc { get; set; }
    public Guid? DeletedByUserId { get; set; }
}

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";           // stored lower-cased, unique index
    public string PasswordHash { get; set; } = "";    // PBKDF2, see Auth/PasswordHasher.cs
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<Membership> Memberships { get; set; } = new();
}

/// <summary>A workspace is the tenant boundary. Every project/task row carries WorkspaceId
/// and every query is scoped by a verified membership — never by a client-supplied id alone.</summary>
public class Workspace : SoftDeletable
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public Guid OwnerUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<Membership> Memberships { get; set; } = new();
}

public class Membership
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Workspace? Workspace { get; set; }
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public WorkspaceRole Role { get; set; } = WorkspaceRole.Member;
    public DateTime JoinedAtUtc { get; set; } = DateTime.UtcNow;
}

public class Project : SoftDeletable
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Color { get; set; } = "#4F46E5";
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; } = 1; // optimistic-concurrency token
}

public class TaskItem : SoftDeletable
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public TaskState Status { get; set; } = TaskState.Todo;
    public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public Guid? AssigneeUserId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime? DueAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; } = 1; // optimistic-concurrency token, echoed as ETag
}

/// <summary>Append-only trail. Written in the same SaveChanges as the mutation it describes,
/// so an action and its audit row commit or roll back together.</summary>
public class AuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid ActorUserId { get; set; }
    public string Action { get; set; } = "";       // e.g. task.created, task.status_changed
    public string EntityType { get; set; } = "";   // Task / Project / Workspace / Member
    public Guid EntityId { get; set; }
    public string? Details { get; set; }           // human-readable summary (no secrets/PII beyond names)
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One row per (workspace, key). Lets a client safely retry a POST after a timeout:
/// the replay returns the originally created task instead of creating a duplicate.</summary>
public class IdempotencyRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public string Key { get; set; } = "";
    public string RequestHash { get; set; } = "";  // SHA-256 of canonical payload
    public Guid ResourceId { get; set; }           // created task id
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class WebhookSubscription : SoftDeletable
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Url { get; set; } = "";
    public string Events { get; set; } = "task.created,task.status_changed"; // comma-separated
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Outbox-style delivery log. Rows are written with the mutation; a dispatcher
/// (stub here — see Services/WebhookDispatcher.cs) would POST them with HMAC signing + retries.</summary>
public class WebhookDelivery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid SubscriptionId { get; set; }
    public string EventType { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    public string Status { get; set; } = "Queued"; // Queued | Delivered | Failed
    public int Attempts { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Written by the background reminder worker when it processes a queued job.</summary>
public class ReminderDelivery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid TaskId { get; set; }
    public Guid? ForUserId { get; set; }
    public string Message { get; set; } = "";
    public string Channel { get; set; } = "log"; // swap for email/push/Slack in production
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
