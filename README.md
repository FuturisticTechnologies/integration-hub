# integration-hub

.NET 10 microservice providing **integration with external HRMS and accounting
platforms** — requirement 2.3 in `docs/01-requirements.md`.

Outbound work uses the **outbox pattern**: an event is recorded first and
delivered afterwards by a background dispatcher. A vendor being slow or down
never blocks or rolls back a pay run.

---

## How it fits the platform

Identical integration contract to `hmrc-rti-service` — same shared HS256 token,
same `X-Tenant-ID` precedence, same `{"detail": ...}` error envelope, same
`Idempotency-Key` semantics, same RLS session variables, same boot-time SQL
migrations. See that service's README for the full table.

Permissions map onto codes the platform already issues:

| Policy | Satisfied by |
|---|---|
| `integrations:read` | `payroll:read` or `integrations:read` |
| `integrations:manage` | `tenants:manage` or `integrations:manage` |

Managing an integration is an administrative act, hence `tenants:manage` rather
than `payroll:run`.

## API

| Method | Path | Policy |
|---|---|---|
| `GET` | `/api/v1/health`, `/health/ready`, `/meta` | anonymous |
| `GET` | `/api/v1/integrations/connections` | `integrations:read` |
| `POST` | `/api/v1/integrations/connections` | `integrations:manage` |
| `GET` | `/api/v1/integrations/connections/{id}` | `integrations:read` |
| `POST` | `/api/v1/integrations/connections/{id}/test` | `integrations:manage` |
| `POST` | `/api/v1/integrations/events` | `integrations:manage` |
| `GET` | `/api/v1/integrations/events` | `integrations:read` |
| `GET` | `/api/v1/integrations/events/{id}` | `integrations:read` |
| `GET` | `/api/v1/integrations/events/{id}/attempts` | `integrations:read` |
| `POST` | `/api/v1/integrations/events/{id}/replay` | `integrations:manage` |

`POST /events` returns **202 Accepted**, not 201 — the event is recorded, not
yet delivered.

## Credentials are never stored

A connection holds a **`credential_reference`**, which is a lookup key. The
secret itself lives in the secret store and is resolved per tenant at delivery
time. A database dump is therefore not a credential leak, and each tenant gets
its own principal rather than a shared pool connection — the constraint raised
when row-level security was chosen during mobilisation.

`ISecretResolver` is the seam: the shipped `ConfigurationSecretResolver` reads
`Secrets:<reference>` from configuration (so `Secrets__xero-tenant-a` as an
environment variable works). Swap it for a vault-backed implementation in
staging and production.

Every outbound request is HMAC-signed:

```
X-Payroll-Signature: sha256=HEX( HMAC(secret, "{timestamp}.{body}") )
X-Payroll-Timestamp: <unix seconds>
```

The timestamp is inside the signed material, so a captured request cannot be
replayed later against a receiver that enforces a freshness window.

## Delivery semantics

- **Dedupe key** is required on every event and is unique per tenant + connection.
  The same pay run cannot be posted to the same ledger twice, however many times
  an upstream caller retries. Re-enqueueing an existing key returns the original
  event rather than creating a second one.
- **Backoff** is exponential and capped: 1, 2, 4, 8, 16, 30 minutes, six attempts.
  Capped because a vendor down for half an hour is an incident, not something to
  keep quietly retrying into next week.
- **Permanent failures** (4xx that is not 401/403/408/429) go straight to
  `Abandoned`. Replaying a malformed payload unchanged only delays the operator
  finding out.
- **Claiming** uses a conditional `UPDATE` with a rows-affected check, so two
  dispatcher instances cannot deliver the same event twice.
- Every attempt is written to an **append-only** `delivery_attempts` table —
  evidence of what was sent, when, and what the remote said back.

```
Pending ──> Delivering ──> Delivered            (terminal)
   ▲             ├────────> Failed ──> (backoff) ──┘
   │             └────────> Abandoned              (terminal, needs replay)
   └── replay ────────────────────┘
```

The dispatcher is the one place in either .NET service that deliberately
bypasses the RLS tenant predicate: it works across all tenants, as a background
job with no request principal, using a superuser Postgres session.

## Running it

```bash
& "C:\Program Files\dotnet\dotnet.exe" test tests/Integration.Hub.Tests

docker compose -f ../docker-compose.platform.yml up --build
```

Service listens on **:8082** in the platform stack.

With no secret configured for a connection, deliveries are **simulated** and
logged as such, so the outbox lifecycle is exercisable without a vendor sandbox.
Turn `Connectors__SimulateWhenUnconfigured` off in production so a missing
credential fails loudly instead of reporting a journal that was never posted.

## Layout

```
src/Integration.Hub.Api/
  Platform/       auth, request pipeline, migrator, idempotency  (shared, verbatim, with hmrc-rti-service)
  Domain/         connections, events, attempts, delivery policy
  Infrastructure/ EF Core context, connectors, secret resolver
  Application/    connection + outbox service, background dispatcher
  Endpoints/      minimal-API route definitions
migrations/       ordered SQL, applied on boot
tests/            80 unit tests, no database required
```

The test count above is collected cases, not test methods — `[Theory]` rows
count individually, which is what the runner reports. Reproduce it with:

```bash
dotnet test tests/Integration.Hub.Tests --list-tests
```

Quote that number rather than a remembered one. This figure was documented as
23, then 72, and was wrong both times within a sprint of being written — not
because anyone estimated, but because later tickets added tests and nobody came
back to the README.
