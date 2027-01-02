using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace TaskFlow.Tests;

/// <summary>Each test gets a fresh API host + fresh SQLite file, so tests are isolated
/// and exercise the real HTTP pipeline (auth, rate limiting, EF, background worker).</summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"taskflow-test-{Guid.NewGuid():N}.db");
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // Environment variables load after appsettings.json in WebApplication.CreateBuilder,
        // so they reliably override it (ConfigureAppConfiguration ordering does not with
        // minimal hosting). Tests in this class run sequentially, so per-factory values are safe.
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        Environment.SetEnvironmentVariable("Jwt__SigningKey", "test-signing-key-at-least-32-characters-long!!");
        Environment.SetEnvironmentVariable("Seed__Enabled", "false");
        Environment.SetEnvironmentVariable("RateLimit__PermitLimit", "100000");
        Environment.SetEnvironmentVariable("RateLimit__AuthPermitLimit", "100000");
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}

public class ApiTests : IDisposable
{
    private readonly ApiFactory _factory = new();
    private readonly HttpClient _client;
    public ApiTests() => _client = _factory.CreateClient();
    public void Dispose() { _client.Dispose(); _factory.Dispose(); }

    // ---------- helpers ----------
    private async Task<(string Token, Guid WorkspaceId, Guid UserId)> RegisterAsync(
        string email, string name = "Test User", string workspace = "Test WS")
    {
        var res = await _client.PostAsJsonAsync("/api/auth/register",
            new { name, email, password = "Password123!", workspaceName = workspace });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        return (doc.GetProperty("token").GetString()!,
                doc.GetProperty("defaultWorkspace").GetProperty("id").GetGuid(),
                doc.GetProperty("user").GetProperty("id").GetGuid());
    }

    private HttpClient Authed(string token)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private async Task<Guid> CreateProjectAsync(HttpClient c, Guid ws, string name = "Project A")
    {
        var res = await c.PostAsJsonAsync($"/api/workspaces/{ws}/projects", new { name });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> CreateTaskAsync(HttpClient c, Guid ws, Guid projectId,
        string title, string? priority = null, string? idempotencyKey = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{ws}/tasks")
        { Content = JsonContent.Create(new { projectId, title, priority }) };
        if (idempotencyKey is not null) req.Headers.Add("Idempotency-Key", idempotencyKey);
        var res = await c.SendAsync(req);
        Assert.True(res.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            $"Create task failed: {res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    // ---------- tests ----------

    [Fact]
    public async Task Auth_RegisterThenLogin_WrongPasswordRejected()
    {
        var (token, _, _) = await RegisterAsync("a@test.dev");
        Assert.False(string.IsNullOrWhiteSpace(token));

        var ok = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "a@test.dev", password = "Password123!" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var bad = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "a@test.dev", password = "WrongPassword1" });
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);

        var dup = await _client.PostAsJsonAsync("/api/auth/register",
            new { name = "Copy", email = "a@test.dev", password = "Password123!" });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

        var anon = await _client.GetAsync("/api/workspaces");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
    }

    [Fact]
    public async Task TenantIsolation_NonMemberCannotSeeOrTouchOtherWorkspace()
    {
        var (aliceToken, aliceWs, _) = await RegisterAsync("alice@test.dev", "Alice", "Alice WS");
        var (bobToken, _, _) = await RegisterAsync("bob@test.dev", "Bob", "Bob WS");
        var alice = Authed(aliceToken); var bob = Authed(bobToken);
        var projectId = await CreateProjectAsync(alice, aliceWs);
        var task = await CreateTaskAsync(alice, aliceWs, projectId, "Alice secret task");

        // Bob probing Alice's workspace: 404 everywhere (existence not confirmable).
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/workspaces/{aliceWs}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/workspaces/{aliceWs}/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await bob.GetAsync($"/api/workspaces/{aliceWs}/tasks/{task.GetProperty("id").GetGuid()}")).StatusCode);
        var bobCreate = await bob.PostAsJsonAsync($"/api/workspaces/{aliceWs}/tasks",
            new { projectId, title = "Injected task" });
        Assert.Equal(HttpStatusCode.NotFound, bobCreate.StatusCode);

        // Alice still sees exactly her one task.
        var list = JsonDocument.Parse(await (await alice.GetAsync($"/api/workspaces/{aliceWs}/tasks"))
            .Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1, list.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Roles_MemberCannotManageMembersOrReadAuditLog()
    {
        var (adminToken, ws, _) = await RegisterAsync("admin@test.dev", "Admin");
        await RegisterAsync("member@test.dev", "Member");
        var admin = Authed(adminToken);

        var add = await admin.PostAsJsonAsync($"/api/workspaces/{ws}/members",
            new { email = "member@test.dev", role = "Member" });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        var login = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "member@test.dev", password = "Password123!" });
        var memberToken = JsonDocument.Parse(await login.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        var member = Authed(memberToken);

        // Member can read tasks, but admin-only surfaces are 403.
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync($"/api/workspaces/{ws}/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/api/workspaces/{ws}/audit-log")).StatusCode);
        var memberAdd = await member.PostAsJsonAsync($"/api/workspaces/{ws}/members",
            new { email = "admin@test.dev", role = "Admin" });
        Assert.Equal(HttpStatusCode.Forbidden, memberAdd.StatusCode);
    }

    [Fact]
    public async Task Idempotency_ReplayReturnsSameTask_DifferentPayloadConflicts()
    {
        var (token, ws, _) = await RegisterAsync("idem@test.dev");
        var c = Authed(token);
        var projectId = await CreateProjectAsync(c, ws);

        var first = await CreateTaskAsync(c, ws, projectId, "Pay invoice", idempotencyKey: "key-1");
        var replay = await CreateTaskAsync(c, ws, projectId, "Pay invoice", idempotencyKey: "key-1");
        Assert.Equal(first.GetProperty("id").GetGuid(), replay.GetProperty("id").GetGuid());

        var list = JsonDocument.Parse(await (await c.GetAsync($"/api/workspaces/{ws}/tasks"))
            .Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1, list.GetProperty("totalCount").GetInt32()); // no duplicate created

        var conflictReq = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{ws}/tasks")
        { Content = JsonContent.Create(new { projectId, title = "Different title" }) };
        conflictReq.Headers.Add("Idempotency-Key", "key-1");
        Assert.Equal(HttpStatusCode.Conflict, (await c.SendAsync(conflictReq)).StatusCode);
    }

    [Fact]
    public async Task Pagination_Filtering_AndSorting()
    {
        var (token, ws, _) = await RegisterAsync("page@test.dev");
        var c = Authed(token);
        var projectId = await CreateProjectAsync(c, ws);
        for (var i = 1; i <= 7; i++)
            await CreateTaskAsync(c, ws, projectId, $"Task {i}", priority: i <= 3 ? "High" : "Low");

        var page2 = JsonDocument.Parse(await (await c.GetAsync(
            $"/api/workspaces/{ws}/tasks?page=2&pageSize=3&sort=title")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(7, page2.GetProperty("totalCount").GetInt32());
        Assert.Equal(3, page2.GetProperty("totalPages").GetInt32());
        Assert.Equal(3, page2.GetProperty("items").GetArrayLength());
        Assert.Equal("Task 4", page2.GetProperty("items")[0].GetProperty("title").GetString());

        var high = JsonDocument.Parse(await (await c.GetAsync(
            $"/api/workspaces/{ws}/tasks?priority=High")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(3, high.GetProperty("totalCount").GetInt32());

        var search = JsonDocument.Parse(await (await c.GetAsync(
            $"/api/workspaces/{ws}/tasks?search=Task%205")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1, search.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task SoftDelete_HidesTask_RestoreBringsItBack()
    {
        var (token, ws, _) = await RegisterAsync("soft@test.dev");
        var c = Authed(token);
        var projectId = await CreateProjectAsync(c, ws);
        var task = await CreateTaskAsync(c, ws, projectId, "Delete me");
        var id = task.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent,
            (await c.DeleteAsync($"/api/workspaces/{ws}/tasks/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await c.GetAsync($"/api/workspaces/{ws}/tasks/{id}")).StatusCode);

        var restored = await c.PostAsync($"/api/workspaces/{ws}/tasks/{id}/restore", null);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await c.GetAsync($"/api/workspaces/{ws}/tasks/{id}")).StatusCode);
    }

    [Fact]
    public async Task AuditLog_RecordsTaskLifecycle()
    {
        var (token, ws, _) = await RegisterAsync("audit@test.dev");
        var c = Authed(token);
        var projectId = await CreateProjectAsync(c, ws);
        var task = await CreateTaskAsync(c, ws, projectId, "Audited task");
        var id = task.GetProperty("id").GetGuid();
        await c.DeleteAsync($"/api/workspaces/{ws}/tasks/{id}");

        var audit = JsonDocument.Parse(await (await c.GetAsync(
            $"/api/workspaces/{ws}/audit-log?pageSize=50")).Content.ReadAsStringAsync()).RootElement;
        var actions = audit.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("action").GetString()).ToList();
        Assert.Contains("task.created", actions);
        Assert.Contains("task.deleted", actions);
        Assert.Contains("project.created", actions);
    }

    [Fact]
    public async Task OptimisticConcurrency_StaleVersionConflicts()
    {
        var (token, ws, _) = await RegisterAsync("occ@test.dev");
        var c = Authed(token);
        var projectId = await CreateProjectAsync(c, ws);
        var task = await CreateTaskAsync(c, ws, projectId, "Race me");
        var id = task.GetProperty("id").GetGuid();
        var version = task.GetProperty("version").GetInt32();

        var first = await c.PutAsJsonAsync($"/api/workspaces/{ws}/tasks/{id}",
            new { title = "Race me (edited)", status = "InProgress", version });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // Second writer still holding the old version must lose with 409, not silently overwrite.
        var stale = await c.PutAsJsonAsync($"/api/workspaces/{ws}/tasks/{id}",
            new { title = "Stale overwrite", status = "Done", version });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task Validation_AndHealth_AndStatsCache()
    {
        var health = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        var ready = await _client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        var (token, ws, _) = await RegisterAsync("valid@test.dev");
        var c = Authed(token);
        var projectId = await CreateProjectAsync(c, ws);

        var invalid = await c.PostAsJsonAsync($"/api/workspaces/{ws}/tasks",
            new { projectId, title = "x" }); // title too short
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // Whitespace passes a raw length check but trims to an empty title.
        var blankTitle = await c.PostAsJsonAsync($"/api/workspaces/{ws}/tasks",
            new { projectId, title = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, blankTitle.StatusCode);

        var badProject = await c.PostAsJsonAsync($"/api/workspaces/{ws}/tasks",
            new { projectId = Guid.NewGuid(), title = "Valid title" });
        Assert.Equal(HttpStatusCode.BadRequest, badProject.StatusCode);

        // Same whitespace gap for project names, on both create and update:
        // padding passes the raw length check but trims below the 2-char minimum.
        var blankProject = await c.PostAsJsonAsync($"/api/workspaces/{ws}/projects",
            new { name = " a " });
        Assert.Equal(HttpStatusCode.BadRequest, blankProject.StatusCode);

        var blankRename = await c.PutAsJsonAsync($"/api/workspaces/{ws}/projects/{projectId}",
            new { name = " b ", version = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, blankRename.StatusCode);

        var stats1 = await c.GetAsync($"/api/workspaces/{ws}/stats");
        Assert.Equal("MISS", stats1.Headers.GetValues("X-Cache").Single());
        var stats2 = await c.GetAsync($"/api/workspaces/{ws}/stats");
        Assert.Equal("HIT", stats2.Headers.GetValues("X-Cache").Single());
    }

    [Fact]
    public async Task WebhookDeliveryQueued_AndReminderProcessedInBackground()
    {
        var (token, ws, _) = await RegisterAsync("hooks@test.dev");
        var c = Authed(token);
        var projectId = await CreateProjectAsync(c, ws);

        var hook = await c.PostAsJsonAsync($"/api/workspaces/{ws}/webhooks",
            new { url = "https://example.com/hook", events = "task.created" });
        Assert.Equal(HttpStatusCode.Created, hook.StatusCode);

        var task = await CreateTaskAsync(c, ws, projectId, "Hooked task");
        var deliveries = JsonDocument.Parse(await (await c.GetAsync(
            $"/api/workspaces/{ws}/webhook-deliveries")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1, deliveries.GetProperty("totalCount").GetInt32());
        Assert.Equal("Queued", deliveries.GetProperty("items")[0].GetProperty("status").GetString());

        var remind = await c.PostAsync(
            $"/api/workspaces/{ws}/tasks/{task.GetProperty("id").GetGuid()}/remind", null);
        Assert.Equal(HttpStatusCode.Accepted, remind.StatusCode);

        // Background worker should record the delivery shortly after.
        for (var attempt = 0; attempt < 25; attempt++)
        {
            var reminders = JsonDocument.Parse(await (await c.GetAsync(
                $"/api/workspaces/{ws}/reminders")).Content.ReadAsStringAsync()).RootElement;
            if (reminders.GetProperty("totalCount").GetInt32() >= 1) return;
            await Task.Delay(200);
        }
        Assert.Fail("Reminder was not processed by the background worker within 5s.");
    }
}
