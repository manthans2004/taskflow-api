using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TaskFlow.Api.Data;
using TaskFlow.Api.Domain;

namespace TaskFlow.Api.Services;

// ---------- Cache abstraction (Redis-shaped, in-memory fallback) ----------

/// <summary>
/// Cache-aside abstraction with the operations a Redis implementation would expose
/// (get-or-set with TTL, key invalidation). The default implementation is in-process
/// IMemoryCache so the app runs with zero infrastructure; swapping in Redis means
/// implementing this interface with StackExchange.Redis — callers don't change.
/// </summary>
public interface ICacheService
{
    Task<T?> GetOrSetAsync<T>(string key, TimeSpan ttl, Func<Task<T>> factory);
    bool TryGet<T>(string key, out T? value);
    void Invalidate(string key);
}

public class InMemoryCacheService(IMemoryCache cache) : ICacheService
{
    public async Task<T?> GetOrSetAsync<T>(string key, TimeSpan ttl, Func<Task<T>> factory)
    {
        if (cache.TryGetValue(key, out T? hit)) return hit;
        var value = await factory();
        cache.Set(key, value, ttl);
        return value;
    }
    public bool TryGet<T>(string key, out T? value) => cache.TryGetValue(key, out value);
    public void Invalidate(string key) => cache.Remove(key);
}

// ---------- Audit + webhook outbox ----------

/// <summary>Stages audit rows and webhook deliveries on the same DbContext as the mutation,
/// so they commit atomically with it (transactional outbox pattern, simplified).</summary>
public class ActivityService(AppDbContext db)
{
    public void Audit(Guid workspaceId, Guid actorId, string action, string entityType, Guid entityId, string? details = null) =>
        db.AuditLogs.Add(new AuditLog
        {
            WorkspaceId = workspaceId, ActorUserId = actorId, Action = action,
            EntityType = entityType, EntityId = entityId, Details = details
        });

    public async Task QueueWebhooksAsync(Guid workspaceId, string eventType, object payload)
    {
        var subs = await db.WebhookSubscriptions
            .Where(s => s.WorkspaceId == workspaceId && s.IsActive).ToListAsync();
        foreach (var s in subs.Where(s => s.Events.Split(',').Select(e => e.Trim()).Contains(eventType)))
        {
            db.WebhookDeliveries.Add(new WebhookDelivery
            {
                WorkspaceId = workspaceId, SubscriptionId = s.Id, EventType = eventType,
                PayloadJson = JsonSerializer.Serialize(payload)
            });
        }
    }
}

/// <summary>
/// Dispatcher stub: in production this hosted service would poll Queued deliveries, POST them
/// with an HMAC signature header, retry with exponential backoff, and mark Delivered/Failed.
/// It deliberately does NOT make outbound HTTP calls here (avoids SSRF surface in a demo and
/// keeps tests hermetic) — the delivery log is the observable contract.
/// </summary>
public class WebhookDispatcherStub(ILogger<WebhookDispatcherStub> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("Webhook dispatcher stub started (deliveries are logged, not sent).");
        await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}

// ---------- Background reminder queue ----------

public record ReminderJob(Guid WorkspaceId, Guid TaskId, Guid? ForUserId, string Message);

/// <summary>In-memory queue abstraction (bounded channel = backpressure). Swap for
/// Azure Service Bus / RabbitMQ / SQS behind this interface when scaling beyond one instance.</summary>
public interface IReminderQueue
{
    ValueTask EnqueueAsync(ReminderJob job, CancellationToken ct = default);
    IAsyncEnumerable<ReminderJob> ReadAllAsync(CancellationToken ct);
}

public class InMemoryReminderQueue : IReminderQueue
{
    private readonly Channel<ReminderJob> _channel =
        Channel.CreateBounded<ReminderJob>(new BoundedChannelOptions(1000)
        { FullMode = BoundedChannelFullMode.Wait });

    public ValueTask EnqueueAsync(ReminderJob job, CancellationToken ct = default) =>
        _channel.Writer.WriteAsync(job, ct);
    public IAsyncEnumerable<ReminderJob> ReadAllAsync(CancellationToken ct) =>
        _channel.Reader.ReadAllAsync(ct);
}

/// <summary>Consumes reminder jobs off the request path and records a delivery row.
/// A real deployment would send email/push/Slack here instead of (only) logging.</summary>
public class ReminderWorker(IReminderQueue queue, IServiceScopeFactory scopes,
    ILogger<ReminderWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ReminderDeliveries.Add(new ReminderDelivery
                {
                    WorkspaceId = job.WorkspaceId, TaskId = job.TaskId,
                    ForUserId = job.ForUserId, Message = job.Message
                });
                await db.SaveChangesAsync(stoppingToken);
                log.LogInformation("Reminder delivered for task {TaskId}: {Message}", job.TaskId, job.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Reminder job failed for task {TaskId}", job.TaskId);
            }
        }
    }
}

// ---------- Tenant guard ----------

/// <summary>
/// The tenant-isolation chokepoint. Every workspace-scoped endpoint resolves the caller's
/// membership through here first; a non-member gets 404 (not 403) so workspace ids of other
/// tenants aren't even confirmable. Role checks layer on top of membership.
/// </summary>
public class TenantGuard(AppDbContext db)
{
    public async Task<Membership?> MembershipAsync(Guid workspaceId, Guid userId) =>
        await db.Memberships.AsNoTracking()
            .FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId);
}
