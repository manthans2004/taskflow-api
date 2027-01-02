using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TaskFlow.Api.Auth;
using TaskFlow.Api.Data;
using TaskFlow.Api.Domain;
using TaskFlow.Api.Dtos;
using TaskFlow.Api.Services;

namespace TaskFlow.Api.Controllers;

/// <summary>Base for workspace-scoped controllers: resolves tenant membership before anything else.</summary>
[ApiController, Authorize]
public abstract class TenantControllerBase(TenantGuard guard) : ControllerBase
{
    protected Guid UserId => CurrentUser.Id(User);

    /// <returns>(membership, null) on success; (null, 404) for non-members — 404, not 403,
    /// so other tenants' workspace ids cannot be probed. Role failures return 403.</returns>
    protected async Task<(Membership?, IActionResult?)> RequireAsync(
        Guid workspaceId, WorkspaceRole? role = null)
    {
        var m = await guard.MembershipAsync(workspaceId, UserId);
        if (m is null) return (null, NotFound(new { error = "Workspace not found." }));
        if (role == WorkspaceRole.Admin && m.Role != WorkspaceRole.Admin)
            return (null, StatusCode(403, new { error = "This action requires the Admin role." }));
        return (m, null);
    }

    protected static (int Page, int PageSize) Paging(int page, int pageSize) =>
        (Math.Max(1, page), Math.Clamp(pageSize, 1, 100));
}

// ============================== Auth ==============================

[ApiController, Route("api/auth"), EnableRateLimiting("auth")]
public class AuthController(AppDbContext db, JwtTokenService jwt, ActivityService activity) : ControllerBase
{
    [HttpPost("register"), AllowAnonymous]
    public async Task<IActionResult> Register(RegisterRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.Email == email))
            return Conflict(new { error = "An account with this email already exists." });

        var user = new User { Name = req.Name.Trim(), Email = email, PasswordHash = PasswordHasher.Hash(req.Password) };
        var wsName = string.IsNullOrWhiteSpace(req.WorkspaceName) ? $"{req.Name.Trim()}'s workspace" : req.WorkspaceName.Trim();
        var ws = new Workspace
        {
            Name = wsName, OwnerUserId = user.Id,
            Slug = $"{Mapping.Slugify(wsName)}-{Guid.NewGuid().ToString("N")[..6]}"
        };
        db.Users.Add(user); db.Workspaces.Add(ws);
        db.Memberships.Add(new Membership { WorkspaceId = ws.Id, UserId = user.Id, Role = WorkspaceRole.Admin });
        activity.Audit(ws.Id, user.Id, "workspace.created", "Workspace", ws.Id, $"Workspace '{ws.Name}' created");
        await db.SaveChangesAsync();

        var (token, expires) = jwt.Issue(user);
        return Created($"/api/workspaces/{ws.Id}",
            new AuthResponse(token, expires, user.ToDto(), ws.ToDto(WorkspaceRole.Admin)));
    }

    [HttpPost("login"), AllowAnonymous]
    public async Task<IActionResult> Login(LoginRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        // Same response for unknown email and wrong password (no account enumeration).
        if (user is null || !PasswordHasher.Verify(req.Password, user.PasswordHash))
            return Unauthorized(new { error = "Invalid email or password." });

        var membership = await db.Memberships.Include(m => m.Workspace)
            .Where(m => m.UserId == user.Id).OrderBy(m => m.JoinedAtUtc).FirstOrDefaultAsync();
        if (membership?.Workspace is null)
            return StatusCode(409, new { error = "Account has no workspace. Contact support." });

        var (token, expires) = jwt.Issue(user);
        return Ok(new AuthResponse(token, expires, user.ToDto(), membership.Workspace.ToDto(membership.Role)));
    }

    [HttpGet("me"), Authorize]
    public async Task<IActionResult> Me()
    {
        var userId = CurrentUser.Id(User);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return Unauthorized();
        var workspaces = await db.Memberships.AsNoTracking().Include(m => m.Workspace)
            .Where(m => m.UserId == userId)
            .Select(m => new { m.Workspace!.Id, m.Workspace.Name, m.Workspace.Slug, Role = m.Role.ToString() })
            .ToListAsync();
        return Ok(new { user = user.ToDto(), workspaces });
    }
}

// ============================== Workspaces ==============================

[Route("api/workspaces")]
public class WorkspacesController(AppDbContext db, TenantGuard guard, ActivityService activity,
    ICacheService cache) : TenantControllerBase(guard)
{
    [HttpPost]
    public async Task<IActionResult> Create(CreateWorkspaceRequest req)
    {
        var ws = new Workspace
        {
            Name = req.Name.Trim(), OwnerUserId = UserId,
            Slug = $"{Mapping.Slugify(req.Name)}-{Guid.NewGuid().ToString("N")[..6]}"
        };
        db.Workspaces.Add(ws);
        db.Memberships.Add(new Membership { WorkspaceId = ws.Id, UserId = UserId, Role = WorkspaceRole.Admin });
        activity.Audit(ws.Id, UserId, "workspace.created", "Workspace", ws.Id, $"Workspace '{ws.Name}' created");
        await db.SaveChangesAsync();
        return Created($"/api/workspaces/{ws.Id}", ws.ToDto(WorkspaceRole.Admin));
    }

    [HttpGet]
    public async Task<IActionResult> ListMine() =>
        Ok(await db.Memberships.AsNoTracking().Include(m => m.Workspace)
            .Where(m => m.UserId == UserId).OrderBy(m => m.JoinedAtUtc)
            .Select(m => new WorkspaceDto(m.Workspace!.Id, m.Workspace.Name, m.Workspace.Slug,
                m.Role.ToString(), m.Workspace.CreatedAtUtc)).ToListAsync());

    [HttpGet("{workspaceId:guid}")]
    public async Task<IActionResult> Get(Guid workspaceId)
    {
        var (m, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        var ws = await db.Workspaces.AsNoTracking().FirstAsync(w => w.Id == workspaceId);
        return Ok(ws.ToDto(m!.Role));
    }

    [HttpGet("{workspaceId:guid}/members")]
    public async Task<IActionResult> Members(Guid workspaceId)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        return Ok(await db.Memberships.AsNoTracking().Include(m => m.User)
            .Where(m => m.WorkspaceId == workspaceId).OrderBy(m => m.JoinedAtUtc)
            .Select(m => new MemberDto(m.UserId, m.User!.Name, m.User.Email, m.Role.ToString(), m.JoinedAtUtc))
            .ToListAsync());
    }

    /// <summary>Admin-only. Adds an already-registered user (email-invite flow for unregistered
    /// users is out of scope; see README tradeoffs).</summary>
    [HttpPost("{workspaceId:guid}/members")]
    public async Task<IActionResult> AddMember(Guid workspaceId, AddMemberRequest req)
    {
        var (_, err) = await RequireAsync(workspaceId, WorkspaceRole.Admin); if (err is not null) return err;
        var email = req.Email.Trim().ToLowerInvariant();
        var invitee = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        if (invitee is null) return NotFound(new { error = "No registered user with that email. Ask them to register first." });
        if (await db.Memberships.AnyAsync(m => m.WorkspaceId == workspaceId && m.UserId == invitee.Id))
            return Conflict(new { error = "User is already a member of this workspace." });

        var role = Enum.Parse<WorkspaceRole>(req.Role);
        var membership = new Membership { WorkspaceId = workspaceId, UserId = invitee.Id, Role = role };
        db.Memberships.Add(membership);
        activity.Audit(workspaceId, UserId, "member.added", "Member", invitee.Id,
            $"{invitee.Name} added as {role}");
        await db.SaveChangesAsync();
        cache.Invalidate(StatsKey(workspaceId));
        return Created($"/api/workspaces/{workspaceId}/members",
            new MemberDto(invitee.Id, invitee.Name, invitee.Email, role.ToString(), membership.JoinedAtUtc));
    }

    /// <summary>Dashboard aggregate, cache-aside (30s TTL). X-Cache header makes behaviour observable.</summary>
    [HttpGet("{workspaceId:guid}/stats")]
    public async Task<IActionResult> Stats(Guid workspaceId)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        var key = StatsKey(workspaceId);
        var hit = cache.TryGet<WorkspaceStatsDto>(key, out var cached);
        Response.Headers["X-Cache"] = hit ? "HIT" : "MISS";
        if (hit) return Ok(cached);

        var now = DateTime.UtcNow;
        var stats = new WorkspaceStatsDto(workspaceId,
            Projects: await db.Projects.CountAsync(p => p.WorkspaceId == workspaceId),
            Tasks: await db.Tasks.CountAsync(t => t.WorkspaceId == workspaceId),
            OpenTasks: await db.Tasks.CountAsync(t => t.WorkspaceId == workspaceId && t.Status != TaskState.Done),
            OverdueTasks: await db.Tasks.CountAsync(t => t.WorkspaceId == workspaceId
                && t.Status != TaskState.Done && t.DueAtUtc != null && t.DueAtUtc < now),
            DoneTasks: await db.Tasks.CountAsync(t => t.WorkspaceId == workspaceId && t.Status == TaskState.Done),
            Members: await db.Memberships.CountAsync(m => m.WorkspaceId == workspaceId),
            ComputedAtUtc: now);
        await cache.GetOrSetAsync(key, TimeSpan.FromSeconds(30), () => Task.FromResult(stats));
        return Ok(stats);
    }

    [HttpGet("{workspaceId:guid}/audit-log")]
    public async Task<IActionResult> AuditLog(Guid workspaceId, int page = 1, int pageSize = 20)
    {
        var (_, err) = await RequireAsync(workspaceId, WorkspaceRole.Admin); if (err is not null) return err;
        (page, pageSize) = Paging(page, pageSize);
        var q = db.AuditLogs.AsNoTracking().Where(a => a.WorkspaceId == workspaceId)
            .OrderByDescending(a => a.CreatedAtUtc);
        var total = await q.CountAsync();
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(a => new AuditDto(a.Id, a.ActorUserId, a.Action, a.EntityType, a.EntityId, a.Details, a.CreatedAtUtc))
            .ToListAsync();
        return Ok(new PagedResult<AuditDto>(items, page, pageSize, total,
            (int)Math.Ceiling(total / (double)pageSize)));
    }

    [HttpPost("{workspaceId:guid}/webhooks")]
    public async Task<IActionResult> CreateWebhook(Guid workspaceId, CreateWebhookRequest req)
    {
        var (_, err) = await RequireAsync(workspaceId, WorkspaceRole.Admin); if (err is not null) return err;
        var hook = new WebhookSubscription
        {
            WorkspaceId = workspaceId, Url = req.Url,
            Events = string.IsNullOrWhiteSpace(req.Events) ? "task.created,task.status_changed" : req.Events
        };
        db.WebhookSubscriptions.Add(hook);
        activity.Audit(workspaceId, UserId, "webhook.created", "Webhook", hook.Id, $"Webhook for {hook.Events}");
        await db.SaveChangesAsync();
        return Created($"/api/workspaces/{workspaceId}/webhooks",
            new WebhookDto(hook.Id, hook.Url, hook.Events, hook.IsActive, hook.CreatedAtUtc));
    }

    [HttpGet("{workspaceId:guid}/webhook-deliveries")]
    public async Task<IActionResult> WebhookDeliveries(Guid workspaceId, int page = 1, int pageSize = 20)
    {
        var (_, err) = await RequireAsync(workspaceId, WorkspaceRole.Admin); if (err is not null) return err;
        (page, pageSize) = Paging(page, pageSize);
        var q = db.WebhookDeliveries.AsNoTracking().Where(d => d.WorkspaceId == workspaceId)
            .OrderByDescending(d => d.CreatedAtUtc);
        var total = await q.CountAsync();
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(d => new WebhookDeliveryDto(d.Id, d.SubscriptionId, d.EventType, d.Status, d.Attempts, d.CreatedAtUtc))
            .ToListAsync();
        return Ok(new PagedResult<WebhookDeliveryDto>(items, page, pageSize, total,
            (int)Math.Ceiling(total / (double)pageSize)));
    }

    [HttpGet("{workspaceId:guid}/reminders")]
    public async Task<IActionResult> Reminders(Guid workspaceId, int page = 1, int pageSize = 20)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        (page, pageSize) = Paging(page, pageSize);
        var q = db.ReminderDeliveries.AsNoTracking().Where(r => r.WorkspaceId == workspaceId)
            .OrderByDescending(r => r.CreatedAtUtc);
        var total = await q.CountAsync();
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(r => new ReminderDto(r.Id, r.TaskId, r.ForUserId, r.Message, r.Channel, r.CreatedAtUtc))
            .ToListAsync();
        return Ok(new PagedResult<ReminderDto>(items, page, pageSize, total,
            (int)Math.Ceiling(total / (double)pageSize)));
    }

    internal static string StatsKey(Guid ws) => $"ws:{ws}:stats";
}

// ============================== Projects ==============================

[Route("api/workspaces/{workspaceId:guid}/projects")]
public class ProjectsController(AppDbContext db, TenantGuard guard, ActivityService activity,
    ICacheService cache) : TenantControllerBase(guard)
{
    private async Task<ProjectDto> DtoAsync(Project p) => new(p.Id, p.WorkspaceId, p.Name,
        p.Description, p.Color,
        await db.Tasks.CountAsync(t => t.ProjectId == p.Id),
        await db.Tasks.CountAsync(t => t.ProjectId == p.Id && t.Status != TaskState.Done),
        p.Version, p.CreatedAtUtc, p.UpdatedAtUtc);

    [HttpPost]
    public async Task<IActionResult> Create(Guid workspaceId, CreateProjectRequest req)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        // StringLength counts spaces, so a padded one-character name (" a ")
        // would pass DTO validation and then be trimmed below the minimum.
        if (req.Name.Trim().Length < 2)
            return BadRequest(new { error = "Name must contain at least 2 non-space characters." });
        var p = new Project
        {
            WorkspaceId = workspaceId, Name = req.Name.Trim(), Description = req.Description,
            Color = req.Color ?? "#4F46E5", CreatedByUserId = UserId
        };
        db.Projects.Add(p);
        activity.Audit(workspaceId, UserId, "project.created", "Project", p.Id, $"Project '{p.Name}' created");
        await db.SaveChangesAsync();
        cache.Invalidate(WorkspacesController.StatsKey(workspaceId));
        return Created($"/api/workspaces/{workspaceId}/projects/{p.Id}", await DtoAsync(p));
    }

    [HttpGet]
    public async Task<IActionResult> List(Guid workspaceId, string? search, int page = 1, int pageSize = 20)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        (page, pageSize) = Paging(page, pageSize);
        var q = db.Projects.AsNoTracking().Where(p => p.WorkspaceId == workspaceId);
        if (!string.IsNullOrWhiteSpace(search)) q = q.Where(p => p.Name.Contains(search));
        var total = await q.CountAsync();
        var projects = await q.OrderBy(p => p.Name).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        var items = new List<ProjectDto>();
        foreach (var p in projects) items.Add(await DtoAsync(p));
        return Ok(new PagedResult<ProjectDto>(items, page, pageSize, total,
            (int)Math.Ceiling(total / (double)pageSize)));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid workspaceId, Guid id)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        var p = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id && p.WorkspaceId == workspaceId);
        return p is null ? NotFound(new { error = "Project not found." }) : Ok(await DtoAsync(p));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid workspaceId, Guid id, UpdateProjectRequest req)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        if (req.Name.Trim().Length < 2)
            return BadRequest(new { error = "Name must contain at least 2 non-space characters." });
        var p = await db.Projects.FirstOrDefaultAsync(p => p.Id == id && p.WorkspaceId == workspaceId);
        if (p is null) return NotFound(new { error = "Project not found." });
        if (p.Version != req.Version)
            return Conflict(new { error = "This project was changed by someone else. Reload and retry.", currentVersion = p.Version });
        p.Name = req.Name.Trim(); p.Description = req.Description;
        if (req.Color is not null) p.Color = req.Color;
        p.Version++; p.UpdatedAtUtc = DateTime.UtcNow;
        activity.Audit(workspaceId, UserId, "project.updated", "Project", p.Id, $"Project '{p.Name}' updated");
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { error = "Concurrent update. Reload and retry." }); }
        return Ok(await DtoAsync(p));
    }

    /// <summary>Soft delete (Admin only). Row stays for audit/restore; query filter hides it.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid workspaceId, Guid id)
    {
        var (_, err) = await RequireAsync(workspaceId, WorkspaceRole.Admin); if (err is not null) return err;
        var p = await db.Projects.FirstOrDefaultAsync(p => p.Id == id && p.WorkspaceId == workspaceId);
        if (p is null) return NotFound(new { error = "Project not found." });
        p.IsDeleted = true; p.DeletedAtUtc = DateTime.UtcNow; p.DeletedByUserId = UserId; p.Version++;
        activity.Audit(workspaceId, UserId, "project.deleted", "Project", p.Id, $"Project '{p.Name}' deleted (soft)");
        await db.SaveChangesAsync();
        cache.Invalidate(WorkspacesController.StatsKey(workspaceId));
        return NoContent();
    }
}

// ============================== Tasks ==============================

[Route("api/workspaces/{workspaceId:guid}/tasks")]
public class TasksController(AppDbContext db, TenantGuard guard, ActivityService activity,
    ICacheService cache, IReminderQueue reminders) : TenantControllerBase(guard)
{
    private async Task<bool> IsMemberAsync(Guid ws, Guid userId) =>
        await db.Memberships.AnyAsync(m => m.WorkspaceId == ws && m.UserId == userId);

    /// <summary>
    /// Create a task. Supports Idempotency-Key: retrying with the same key + same payload
    /// returns the original task (200 + Idempotent-Replay: true) instead of a duplicate;
    /// same key + different payload is a 409.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create(Guid workspaceId, CreateTaskRequest req,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        // StringLength counts spaces, so a whitespace-only title would pass DTO
        // validation and then be trimmed to an empty title when stored.
        if (req.Title.Trim().Length < 2)
            return BadRequest(new { error = "Title must contain at least 2 non-space characters." });

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == req.ProjectId && p.WorkspaceId == workspaceId);
        if (project is null) return BadRequest(new { error = "Project does not exist in this workspace." });
        if (req.AssigneeUserId is { } assignee && !await IsMemberAsync(workspaceId, assignee))
            return BadRequest(new { error = "Assignee is not a member of this workspace." });

        string? hash = null;
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            hash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(req))));
            var existing = await db.IdempotencyRecords.AsNoTracking()
                .FirstOrDefaultAsync(i => i.WorkspaceId == workspaceId && i.Key == idempotencyKey);
            if (existing is not null)
            {
                if (existing.RequestHash != hash)
                    return Conflict(new { error = "Idempotency-Key was already used with a different payload." });
                var original = await db.Tasks.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == existing.ResourceId);
                if (original is null) return Conflict(new { error = "Idempotent resource no longer exists." });
                Response.Headers["Idempotent-Replay"] = "true";
                return Ok(original.ToDto());
            }
        }

        var task = new TaskItem
        {
            WorkspaceId = workspaceId, ProjectId = req.ProjectId, Title = req.Title.Trim(),
            Description = req.Description,
            Status = req.Status is null ? TaskState.Todo : Enum.Parse<TaskState>(req.Status),
            Priority = req.Priority is null ? TaskPriority.Medium : Enum.Parse<TaskPriority>(req.Priority),
            AssigneeUserId = req.AssigneeUserId, CreatedByUserId = UserId, DueAtUtc = req.DueAtUtc
        };
        if (task.Status == TaskState.Done) task.CompletedAtUtc = DateTime.UtcNow;
        db.Tasks.Add(task);
        if (idempotencyKey is not null && hash is not null)
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                WorkspaceId = workspaceId, UserId = UserId, Key = idempotencyKey,
                RequestHash = hash, ResourceId = task.Id
            });
        activity.Audit(workspaceId, UserId, "task.created", "Task", task.Id, $"Task '{task.Title}' created");
        await activity.QueueWebhooksAsync(workspaceId, "task.created",
            new { eventType = "task.created", taskId = task.Id, task.Title, workspaceId });
        await db.SaveChangesAsync();
        cache.Invalidate(WorkspacesController.StatsKey(workspaceId));

        if (task.DueAtUtc is { } due && due <= DateTime.UtcNow.AddDays(1) && task.Status != TaskState.Done)
            await reminders.EnqueueAsync(new ReminderJob(workspaceId, task.Id, task.AssigneeUserId,
                $"Task '{task.Title}' is due {due:u}."));

        Response.Headers.ETag = $"\"{task.Version}\"";
        return Created($"/api/workspaces/{workspaceId}/tasks/{task.Id}", task.ToDto());
    }

    /// <summary>Filtered, sorted, paginated list. sort: createdAt|-createdAt|dueAt|priority|title.</summary>
    [HttpGet]
    public async Task<IActionResult> List(Guid workspaceId, Guid? projectId, string? status,
        string? priority, Guid? assigneeId, string? search, bool overdueOnly = false,
        string sort = "-createdAt", int page = 1, int pageSize = 20)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        (page, pageSize) = Paging(page, pageSize);
        var q = db.Tasks.AsNoTracking().Where(t => t.WorkspaceId == workspaceId);
        if (projectId is { } pid) q = q.Where(t => t.ProjectId == pid);
        if (Enum.TryParse<TaskState>(status, true, out var st)) q = q.Where(t => t.Status == st);
        else if (!string.IsNullOrEmpty(status)) return BadRequest(new { error = $"Unknown status '{status}'." });
        if (Enum.TryParse<TaskPriority>(priority, true, out var pr)) q = q.Where(t => t.Priority == pr);
        else if (!string.IsNullOrEmpty(priority)) return BadRequest(new { error = $"Unknown priority '{priority}'." });
        if (assigneeId is { } aid) q = q.Where(t => t.AssigneeUserId == aid);
        if (!string.IsNullOrWhiteSpace(search))
            q = q.Where(t => t.Title.Contains(search) || (t.Description != null && t.Description.Contains(search)));
        if (overdueOnly)
            q = q.Where(t => t.Status != TaskState.Done && t.DueAtUtc != null && t.DueAtUtc < DateTime.UtcNow);

        q = sort switch
        {
            "createdAt" => q.OrderBy(t => t.CreatedAtUtc),
            "dueAt" => q.OrderBy(t => t.DueAtUtc == null).ThenBy(t => t.DueAtUtc),
            "-dueAt" => q.OrderByDescending(t => t.DueAtUtc),
            "priority" => q.OrderByDescending(t => t.Priority).ThenBy(t => t.DueAtUtc),
            "title" => q.OrderBy(t => t.Title),
            _ => q.OrderByDescending(t => t.CreatedAtUtc),
        };
        var total = await q.CountAsync();
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(t => new TaskDto(t.Id, t.WorkspaceId, t.ProjectId, t.Title, t.Description,
                t.Status.ToString(), t.Priority.ToString(), t.AssigneeUserId, t.CreatedByUserId,
                t.DueAtUtc, t.CompletedAtUtc, t.Version, t.CreatedAtUtc, t.UpdatedAtUtc)).ToListAsync();
        return Ok(new PagedResult<TaskDto>(items, page, pageSize, total,
            (int)Math.Ceiling(total / (double)pageSize)));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid workspaceId, Guid id)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        var t = await db.Tasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id && t.WorkspaceId == workspaceId);
        if (t is null) return NotFound(new { error = "Task not found." });
        Response.Headers.ETag = $"\"{t.Version}\"";
        return Ok(t.ToDto());
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid workspaceId, Guid id, UpdateTaskRequest req)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        if (req.Title.Trim().Length < 2)
            return BadRequest(new { error = "Title must contain at least 2 non-space characters." });
        var t = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id && t.WorkspaceId == workspaceId);
        if (t is null) return NotFound(new { error = "Task not found." });
        if (t.Version != req.Version)
            return Conflict(new { error = "This task was changed by someone else. Reload and retry.", currentVersion = t.Version });
        if (req.AssigneeUserId is { } assignee && !await IsMemberAsync(workspaceId, assignee))
            return BadRequest(new { error = "Assignee is not a member of this workspace." });

        var oldStatus = t.Status;
        t.Title = req.Title.Trim(); t.Description = req.Description;
        if (req.Status is not null) t.Status = Enum.Parse<TaskState>(req.Status);
        if (req.Priority is not null) t.Priority = Enum.Parse<TaskPriority>(req.Priority);
        t.AssigneeUserId = req.AssigneeUserId; t.DueAtUtc = req.DueAtUtc;
        t.CompletedAtUtc = t.Status == TaskState.Done ? t.CompletedAtUtc ?? DateTime.UtcNow : null;
        t.Version++; t.UpdatedAtUtc = DateTime.UtcNow;

        var statusChanged = oldStatus != t.Status;
        activity.Audit(workspaceId, UserId,
            statusChanged ? "task.status_changed" : "task.updated", "Task", t.Id,
            statusChanged ? $"Task '{t.Title}' {oldStatus} -> {t.Status}" : $"Task '{t.Title}' updated");
        if (statusChanged)
            await activity.QueueWebhooksAsync(workspaceId, "task.status_changed",
                new { eventType = "task.status_changed", taskId = t.Id, from = oldStatus.ToString(), to = t.Status.ToString(), workspaceId });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { error = "Concurrent update. Reload and retry." }); }
        cache.Invalidate(WorkspacesController.StatsKey(workspaceId));
        Response.Headers.ETag = $"\"{t.Version}\"";
        return Ok(t.ToDto());
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid workspaceId, Guid id)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        var t = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id && t.WorkspaceId == workspaceId);
        if (t is null) return NotFound(new { error = "Task not found." });
        t.IsDeleted = true; t.DeletedAtUtc = DateTime.UtcNow; t.DeletedByUserId = UserId; t.Version++;
        activity.Audit(workspaceId, UserId, "task.deleted", "Task", t.Id, $"Task '{t.Title}' deleted (soft)");
        await db.SaveChangesAsync();
        cache.Invalidate(WorkspacesController.StatsKey(workspaceId));
        return NoContent();
    }

    /// <summary>Undo a soft delete (Admin only).</summary>
    [HttpPost("{id:guid}/restore")]
    public async Task<IActionResult> Restore(Guid workspaceId, Guid id)
    {
        var (_, err) = await RequireAsync(workspaceId, WorkspaceRole.Admin); if (err is not null) return err;
        var t = await db.Tasks.IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == id && t.WorkspaceId == workspaceId);
        if (t is null) return NotFound(new { error = "Task not found." });
        if (!t.IsDeleted) return Conflict(new { error = "Task is not deleted." });
        t.IsDeleted = false; t.DeletedAtUtc = null; t.DeletedByUserId = null; t.Version++;
        activity.Audit(workspaceId, UserId, "task.restored", "Task", t.Id, $"Task '{t.Title}' restored");
        await db.SaveChangesAsync();
        cache.Invalidate(WorkspacesController.StatsKey(workspaceId));
        return Ok(t.ToDto());
    }

    /// <summary>Enqueue a reminder on the background queue (processed off the request path).</summary>
    [HttpPost("{id:guid}/remind")]
    public async Task<IActionResult> Remind(Guid workspaceId, Guid id)
    {
        var (_, err) = await RequireAsync(workspaceId); if (err is not null) return err;
        var t = await db.Tasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id && t.WorkspaceId == workspaceId);
        if (t is null) return NotFound(new { error = "Task not found." });
        await reminders.EnqueueAsync(new ReminderJob(workspaceId, t.Id, t.AssigneeUserId,
            $"Reminder: '{t.Title}' is {t.Status}" + (t.DueAtUtc is { } d ? $", due {d:u}." : ".")));
        return Accepted(new { queued = true, taskId = t.Id });
    }
}
