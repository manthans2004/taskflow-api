# TaskFlow API — multi-tenant task management for small teams

## The problem

Small teams (a 5-person product team, an agency juggling clients, a startup's ops crew) outgrow
spreadsheets and chat threads fast: nobody knows who owns what, what's overdue, or who changed a
deadline. Full-blown tools like Jira are heavy and per-seat pricing adds up, while a naive
"todo app" backend breaks the moment two teams share one deployment — data leaks across teams,
a retried request creates duplicate tasks, and two people editing the same task silently
overwrite each other.

**TaskFlow** is the backend for that middle ground: workspaces (tenants) with members and roles,
projects, and tasks — built with the production concerns a real SaaS needs from day one:
tenant isolation, idempotent writes, optimistic concurrency, an audit trail, soft delete,
background reminders, webhooks, rate limiting, and health checks.

**Who uses it:** small teams that need shared task tracking without enterprise overhead, and
developers who want a reference ASP.NET Core codebase that goes beyond CRUD.

## Demo scenario (2 minutes)

Seed data creates the **Acme Product Team** workspace with two users, two projects
(*Website Relaunch*, *Mobile App*) and five realistic tasks (one critical, one overdue, one blocked).

```bash
dotnet run --project src/TaskFlow.Api
# Swagger UI: http://localhost:5000/swagger   (port shown in console)
```

Log in as the demo admin and explore:

```bash
TOKEN=$(curl -s -X POST http://localhost:5000/api/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"demo@taskflow.dev","password":"Demo123!"}' | jq -r .token)
curl -s http://localhost:5000/api/auth/me -H "Authorization: Bearer $TOKEN" | jq
```

The response contains your workspace id — use it to list tasks, check overdue work, view the
audit log, and read cached workspace stats (watch the `X-Cache: MISS → HIT` header flip).
A second seeded user, `priya@taskflow.dev` / `Demo123!`, is a **Member**: try calling the
audit-log endpoint as Priya and you'll get `403` — role enforcement in action. Register a
brand-new account and try to read Acme's workspace id: you get `404`, because other tenants'
data isn't even confirmable.

## Why this is not a basic CRUD demo

CRUD is the easy 20%. This codebase focuses on the other 80% that real multi-tenant SaaS lives or dies on:

| Concern | How it's handled |
|---|---|
| **Tenant isolation** | Every workspace-scoped route resolves membership first (`TenantGuard`). Non-members get `404`, not `403`, so tenant ids can't be probed. Every query is additionally scoped by `WorkspaceId`. Covered by an integration test where user B attacks user A's workspace. |
| **Idempotent writes** | `POST /tasks` accepts an `Idempotency-Key`. A retry after a network timeout returns the original task (`Idempotent-Replay: true`) instead of a duplicate; reusing the key with a different payload is `409`. |
| **Optimistic concurrency** | Tasks/projects carry a `Version` concurrency token (also sent as `ETag`). A stale writer gets `409` with the current version instead of silently overwriting a teammate's edit. |
| **Audit trail** | Every mutation writes an append-only audit row **in the same transaction** (who, what, when). Admins can page through it. |
| **Soft delete + restore** | Deletes are recoverable; EF query filters hide deleted rows everywhere by default, `IgnoreQueryFilters` is used only for restore. |
| **Roles** | `Admin` vs `Member` enforced per endpoint (member management, audit log, webhooks, project delete, restore are Admin-only). |
| **Background work** | Reminders go through a bounded in-memory queue (`Channel<T>`) consumed by an `IHostedService` worker — the request path never blocks on notifications. Interface is shaped for Service Bus/RabbitMQ/SQS. |
| **Webhooks (outbox)** | Task events write delivery rows transactionally with the mutation; a dispatcher stub logs instead of sending (see tradeoffs). Admins can inspect the delivery log. |
| **Caching** | Workspace stats use cache-aside with a 30s TTL behind a Redis-shaped `ICacheService`; in-memory implementation keeps local dev infra-free. Mutations invalidate. |
| **Abuse protection** | Built-in rate limiting: global per-IP limit + a strict limit on auth endpoints. Passwords are PBKDF2-HMAC-SHA256 (210k iterations, constant-time verify); login errors don't reveal whether an email exists. |
| **Operability** | `/health` (liveness) + `/health/ready` (DB check), structured JSON logging, Swagger/OpenAPI with JWT support, Docker + compose, GitHub Actions CI, integration tests over the real HTTP pipeline. |

## Architecture

```mermaid
flowchart LR
    Client -->|JWT Bearer| API[ASP.NET Core Web API]
    API --> Guard[TenantGuard<br/>membership + role check]
    API --> EF[EF Core]
    EF --> DB[(SQLite locally<br/>SQL Server-ready model)]
    API --> Cache[ICacheService<br/>in-memory, Redis-shaped]
    API --> Queue[IReminderQueue<br/>bounded Channel]
    Queue --> Worker[ReminderWorker<br/>IHostedService]
    Worker --> DB
    API --> Outbox[Webhook deliveries<br/>transactional outbox]
    Outbox -.-> Dispatcher[Dispatcher stub<br/>HMAC + retries in prod]
```

```
src/TaskFlow.Api/
  Program.cs            DI, JWT auth, rate limiting, health checks, Swagger, seeding
  Controllers/          Auth, Workspaces (+members/stats/audit/webhooks), Projects, Tasks
  Domain/Entities.cs    User, Workspace, Membership, Project, TaskItem, AuditLog, ...
  Data/                 AppDbContext (indexes, query filters, concurrency), SeedData
  Auth/                 PBKDF2 password hasher, JWT issuing
  Services/             Cache, reminder queue+worker, audit/webhook activity, TenantGuard
  Dtos/                 Request/response contracts with validation attributes
tests/TaskFlow.Tests/   xUnit integration tests (WebApplicationFactory + temp SQLite)
```

## Setup

Prerequisites: .NET 8 SDK. No database server needed (SQLite file is created automatically).

```bash
dotnet restore TaskFlow.sln
dotnet run --project src/TaskFlow.Api        # seeds demo data in Development
dotnet test TaskFlow.sln                     # integration tests
```

Docker:

```bash
docker compose up --build                    # API on http://localhost:8080, data in a volume
JWT_SIGNING_KEY=$(openssl rand -hex 32) SEED_ENABLED=true docker compose up --build
```

Configuration (env vars / `appsettings.json`): `ConnectionStrings__Default`,
`Jwt__SigningKey` (≥32 chars, required — app fails fast without it), `Jwt__ExpiryMinutes`,
`Seed__Enabled`, `RateLimit__PermitLimit`, `RateLimit__AuthPermitLimit`.

## API examples

```bash
BASE=http://localhost:5000

# Register (creates your first workspace, you're its Admin)
curl -s -X POST $BASE/api/auth/register -H 'Content-Type: application/json' -d '{
  "name":"Asha Rao","email":"asha@example.com","password":"Password123!",
  "workspaceName":"Asha Studio"}'

# Create a project, then a task — safely retryable thanks to the idempotency key
curl -s -X POST $BASE/api/workspaces/$WS/projects -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -d '{"name":"Client Onboarding"}'

curl -s -X POST $BASE/api/workspaces/$WS/tasks -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: onboarding-001' -d '{
  "projectId":"<project-id>","title":"Send welcome kit","priority":"High",
  "dueAtUtc":"2026-12-30T09:00:00Z"}'

# Filtered, sorted, paginated task list
curl -s "$BASE/api/workspaces/$WS/tasks?status=Todo&priority=High&overdueOnly=false&sort=dueAt&page=1&pageSize=20" \
  -H "Authorization: Bearer $TOKEN"

# Update with optimistic concurrency (version must match; stale writes get 409)
curl -s -X PUT $BASE/api/workspaces/$WS/tasks/$TASK -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"title":"Send welcome kit","status":"InProgress","version":1}'

# Admin-only audit trail / cached stats / queue a reminder
curl -s "$BASE/api/workspaces/$WS/audit-log" -H "Authorization: Bearer $TOKEN"
curl -si "$BASE/api/workspaces/$WS/stats" -H "Authorization: Bearer $TOKEN" | grep -i x-cache
curl -s -X POST "$BASE/api/workspaces/$WS/tasks/$TASK/remind" -H "Authorization: Bearer $TOKEN"
```

Key endpoints: `POST /api/auth/register|login`, `GET /api/auth/me`,
`GET|POST /api/workspaces`, `GET|POST /api/workspaces/{id}/members`,
`GET /api/workspaces/{id}/stats|audit-log|reminders|webhook-deliveries`,
`POST /api/workspaces/{id}/webhooks`,
`GET|POST /api/workspaces/{id}/projects`, `GET|PUT|DELETE .../projects/{id}`,
`GET|POST /api/workspaces/{id}/tasks`, `GET|PUT|DELETE .../tasks/{id}`,
`POST .../tasks/{id}/restore|remind`, `GET /health`, `GET /health/ready`.
Full contract: Swagger UI at `/swagger`.

## Design decisions & tradeoffs

- **Workspace id in the route, membership checked per request.** Alternatives (tenant claim in
  the JWT, subdomain tenancy) force re-login on workspace switch or complicate local dev.
  Route + membership check is explicit and testable; the cost is one indexed lookup per request.
- **404 for non-members.** Returning 403 confirms the workspace exists. 404 leaks nothing.
- **SQLite locally, SQL Server-compatible model.** Zero-setup onboarding; the model avoids
  SQLite-only features so production can swap the EF provider. Schema uses `EnsureCreated`
  for first-run simplicity — a real deployment should use EF migrations.
- **PBKDF2 via the framework** instead of pulling in ASP.NET Identity: fewer moving parts for a
  token API, self-describing hash format allows raising iterations later. Identity would be the
  choice if email confirmation / external logins / refresh-token rotation were needed.
- **Short-lived JWT (60 min), no refresh tokens yet.** Simpler and stateless; refresh-token
  rotation with revocation is the natural next step (noted, not faked).
- **In-memory cache/queue behind interfaces.** Runs anywhere with no Redis/broker, but is
  per-instance: horizontal scaling needs the Redis/Service Bus implementations the interfaces
  are shaped for. The reminder queue is bounded, so overload applies backpressure instead of OOM.
- **Webhook dispatcher is a stub on purpose.** Deliveries are recorded transactionally (outbox),
  but nothing is POSTed: a demo shouldn't make arbitrary outbound requests (SSRF surface) and
  tests stay hermetic. Production adds HMAC signing, retries with backoff, and dead-lettering.
- **Members are added by email after they register.** A full invite flow (signed expiring
  invite links + email) is out of scope; the API returns a clear error for unregistered emails.
- **Integer version for concurrency** instead of `rowversion`: portable across SQLite/SQL Server
  and easy for clients to echo back.

## Testing

xUnit integration tests run the real HTTP pipeline (`WebApplicationFactory`) against a fresh
temp SQLite database per test: auth (register/login/duplicate/unauthorized), tenant isolation,
role enforcement, idempotency replay + conflict, pagination/filtering/sorting, soft delete +
restore, audit log contents, optimistic-concurrency conflict, validation, health checks,
stats cache headers, webhook delivery queueing, and background reminder processing.

```bash
dotnet test TaskFlow.sln
```

## License

MIT — see [LICENSE](LICENSE).
