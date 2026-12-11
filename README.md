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

Each policy accepts a configurable list of codes (`PlatformAuth:Policies`), so
dedicated `integrations:*` codes can be added to `SYSTEM_PERMISSIONS` later and
listed alongside the existing ones with no downtime. A route without an explicit
policy fails closed (denied for every caller); anonymous routes must opt out
with `AllowAnonymous`.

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

`GET /events` is newest first and cursor-paginated. Filters: `connectionId`,
`status`, `eventType`, `dedupeKey`, `from` / `to` (on `createdAt`). `limit` is
1-200 (default 50). The response is `{ "items": [...], "nextCursor": "..." }`;
send `nextCursor` back as `cursor` for the next page (`null` on the last page).
Pages stay stable while new events arrive. This replaces the old bare array
capped at 200 rows.

`POST /events` returns **202 Accepted**, not 201 — the event is recorded, not
yet delivered.

## Credentials are never stored

A connection holds a **`credential_reference`**, which is a lookup key. The
secret itself lives in the secret store and is resolved per tenant at delivery
time. A database dump is therefore not a credential leak, and each tenant gets
its own principal rather than a shared pool connection — the constraint raised
when row-level security was chosen during mobilisation.

`ISecretResolver` is the seam: the shipped `ConfigurationSecretResolver` reads
`Secrets:<tenant_id>:<reference>` from configuration (so `Secrets__<tenant_id>__xero` as an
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

## Running it locally

Everything a new developer needs to build, run and test the hub on their own
machine. Commands are given for PowerShell and Git Bash on Windows (Git Bash
commands work unchanged on macOS and Linux), run from the repository root
unless a step says otherwise.

### 1. Prerequisites

| Tool | Version | What it is for |
|---|---|---|
| .NET SDK | **10.0.x**. The projects target `net10.0`, the `Dockerfile` builds on `mcr.microsoft.com/dotnet/sdk:10.0` and CI installs `10.0.x`. There is no `global.json`, so any 10.0 SDK works. | Build, run and test. `dotnet --version` must report `10.x` |
| PostgreSQL | **16**. CI and the payroll API's compose file both use `postgres:16-alpine` | The hub's database and outbox. **Required**: migrations are applied on boot, so the hub will not start without it |
| Docker Desktop, with Compose v2 | Any current release | Runs Postgres (and optionally the hub and the payroll API) in containers. Optional if you already have a Postgres 16 you can reach |
| Git | Any current release | Cloning |
| Payroll API ([`national-insurance`](https://github.com/FuturisticTechnologies/national-insurance)) | Its `development` branch, run with its own `docker compose` (or natively with Python 3.12) | Issues the tokens the hub accepts. The hub never calls it otherwise. Optional for health checks and Swagger; required for any `/api/v1/integrations/*` call |

### 2. Get the code

```bash
git clone https://github.com/FuturisticTechnologies/integration-hub.git
cd integration-hub
git checkout development
```

Day-to-day work happens on `development`; branch from it. `main` is what is
deployed: a push to `main` builds the image and rolls it out to the dev
Container App (`.github/workflows/deploy.yml`).

For the whole platform, clone the payroll API **next to** this repository
(step 4, option B uses it):

```bash
cd ..
git clone https://github.com/FuturisticTechnologies/national-insurance.git
```

### 3. Configure

The committed `src/Integration.Hub.Api/appsettings.json` and `Program.cs`
already hold working local defaults, so a first run needs no configuration at
all:

| Setting | Local default | Why it works |
|---|---|---|
| Database | `Host=localhost;Port=5432;Database=payroll;Username=payroll;Password=payroll_dev_pwd` (built into `Program.cs`, used when neither `ConnectionStrings:Postgres` nor `DATABASE_URL` is set) | Matches the Postgres in step 4 |
| `PlatformAuth:SecretKey` | `change-me-in-production-this-must-be-at-least-32-chars` | Equals the payroll API's default `APP_SECRET_KEY` |
| `Connectors:SimulateWhenUnconfigured` | `true` | A connection with no secret gets a **simulated** delivery, logged as such, so the outbox works without a vendor sandbox |
| `Connectors:DispatchIntervalSeconds` | `15` | How often the dispatcher looks for due events |
| `Secrets:<tenant_id>:<credential_reference>` | none | The secret for a connection, looked up for the owning tenant by its `credential_reference`. Once one is set, that connection's deliveries are real: a Bearer-authenticated, HMAC-signed `POST` to its `base_url` |

Override any of them with environment variables, using a double underscore for
nesting (`ConnectionStrings__Postgres`, `PlatformAuth__SecretKey`,
`Connectors__SimulateWhenUnconfigured`, `Secrets__<reference>`, …), or with a
`src/Integration.Hub.Api/appsettings.Development.json`, which is gitignored and
only loaded when `ASPNETCORE_ENVIRONMENT=Development`.

A credential reference usually contains hyphens, which Git Bash cannot put in
an ordinary variable assignment. Set it like this, or put it under `"Secrets"`
in `appsettings.Development.json`:

```powershell
${env:Secrets__xero-tenant-a} = "<token>"
```

```bash
env 'Secrets__xero-tenant-a=<token>' dotnet run --project src/Integration.Hub.Api
```

Easy to get wrong:

- `PlatformAuth:SecretKey` must be **exactly** the payroll API's
  `APP_SECRET_KEY`, and at least 32 characters. Change one, change both.
- The database is taken from `ConnectionStrings__Postgres` if anything sets it
  (environment, `appsettings.Development.json`, command line), otherwise from
  `DATABASE_URL`, otherwise the local default above. Either variable accepts a
  native connection string or a `postgresql://` URL, including the
  `postgresql+asyncpg://` form the payroll API uses. Set both and
  `ConnectionStrings__Postgres` wins — it is what Azure sets.
- `dotnet run` does not read `.env` files. `.env.example` is only a list of the
  same keys.
- Turn `Connectors__SimulateWhenUnconfigured` off in production, so a missing
  credential fails loudly instead of reporting a journal that was never posted.

### 4. Start Postgres

Pick **one** — both use port 5432.

**A. Postgres on its own**, matching the default connection string:

```bash
docker run -d --name ftpay-postgres -p 5432:5432 -e POSTGRES_USER=payroll -e POSTGRES_PASSWORD=payroll_dev_pwd -e POSTGRES_DB=payroll postgres:16-alpine
docker exec ftpay-postgres pg_isready -U payroll -d payroll
```

**B. The payroll API's stack** — Postgres plus the payroll API on
http://localhost:8000 (and its frontend on 4200). From the `national-insurance`
clone:

```bash
cd ../national-insurance
cp .env.example .env
docker compose up --build -d
```

That Postgres (container `payroll-postgres`) has the same database, user and
password, so the hub's defaults point at it unchanged. The platform shares one
database; each service keeps to its own schema.

There are no migrations to run by hand. On start-up the hub applies every
`migrations/*.sql` file it has not applied before, in filename order, and
records each in `integration.schema_migrations`. The first boot creates the
`integration` schema and logs `migrations.applied 0001_integration_schema`,
then `dispatcher.started`.

### 5. Run the service

**With `dotnet run`** — listens on http://localhost:8082, the port the platform
uses for the hub, as `Development`. Both come from the `http` profile in
`src/Integration.Hub.Api/Properties/launchSettings.json`, so no variables are
needed (PowerShell or Git Bash):

```bash
dotnet run --project src/Integration.Hub.Api
```

To listen elsewhere, pass `--urls` after `--`, which overrides the profile:
`dotnet run --project src/Integration.Hub.Api -- --urls http://localhost:9082`.
The profile is only read by `dotnet run` and IDEs; it is not published, so the
Docker image and Azure never see it. `Ctrl+C` stops it.

**With Docker** — builds the repository's `Dockerfile`. The container listens on
8080, published here as 8082. There is no compose file in this repository.

PowerShell:

```powershell
docker build -t integration-hub .
docker run --rm --name integration-hub -p 8082:8080 `
  -e "ConnectionStrings__Postgres=Host=host.docker.internal;Port=5432;Database=payroll;Username=payroll;Password=payroll_dev_pwd" `
  integration-hub
```

Git Bash:

```bash
docker build -t integration-hub .
docker run --rm --name integration-hub -p 8082:8080 \
  -e "ConnectionStrings__Postgres=Host=host.docker.internal;Port=5432;Database=payroll;Username=payroll;Password=payroll_dev_pwd" \
  integration-hub
```

Inside a container `localhost` is the container itself, hence
`host.docker.internal` (Docker Desktop's name for your machine). The image
already sets `ASPNETCORE_ENVIRONMENT=Development` and
`ASPNETCORE_HTTP_PORTS=8080` and ships `appsettings.json`, so the secret
default still matches the payroll API's; add `-e PlatformAuth__SecretKey=...`
if yours differs, and `-e "Secrets__<reference>=<token>"` for real deliveries.

### 6. Verify

| URL | Expect |
|---|---|
| http://localhost:8082/api/v1/health | `200` `{"status":"ok","service":"integration-hub",…,"environment":"development"}`. Liveness; never touches the database |
| http://localhost:8082/api/v1/health/ready | `200` `{"status":"ready","database":"ok"}`, or `503` when Postgres is unreachable |
| http://localhost:8082/api/v1/meta | Dispatcher settings, including `simulate_when_unconfigured` |
| http://localhost:8082/swagger | Swagger UI (redirects to `/swagger/index.html`) |
| http://localhost:8082/openapi.json | The OpenAPI document |

To call a secured endpoint, log in to the payroll API (running on port 8000 —
step 4, option B) and present its `access_token`. The payroll API seeds a
development admin, whose token carries every permission the hub checks.

PowerShell:

```powershell
$login = Invoke-RestMethod -Method Post -Uri http://localhost:8000/api/v1/auth/login `
  -ContentType "application/json" `
  -Body '{"email":"admin@payrollfuturistic.co.uk","password":"Admin12345!"}'
Invoke-RestMethod -Uri http://localhost:8082/api/v1/integrations/connections `
  -Headers @{ Authorization = "Bearer $($login.access_token)" }
```

Git Bash:

```bash
TOKEN=$(curl -s -X POST http://localhost:8000/api/v1/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"admin@payrollfuturistic.co.uk","password":"Admin12345!"}' \
  | sed -E 's/.*"access_token":"([^"]+)".*/\1/')
curl -s http://localhost:8082/api/v1/integrations/connections -H "Authorization: Bearer $TOKEN"
```

A fresh database returns an empty list (`[]`; PowerShell prints nothing). In
Swagger, click **Authorize** and paste the `access_token` value.

To watch the outbox work end to end, register a connection with no secret and
enqueue an event (Git Bash shown; Swagger's **Try it out** does the same):

```bash
CONN=$(curl -s -X POST http://localhost:8082/api/v1/integrations/connections \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"kind":"Accounting","vendor":"xero","display_name":"Xero (local)","base_url":"https://example.invalid","credential_reference":"xero-local"}' \
  | sed -E 's/.*"id":"([^"]+)".*/\1/')
curl -s -X POST http://localhost:8082/api/v1/integrations/events \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d "{\"connection_id\":\"$CONN\",\"event_type\":\"journal.posted\",\"dedupe_key\":\"payrun-local-1\",\"payload\":{\"amount\":1}}"
```

The event comes back `Pending`. Within one dispatcher interval,
`GET /api/v1/integrations/events/{id}` shows `Delivered`, and `…/attempts`
records `Simulated delivery to xero (Accounting).`

### 7. Tests

```bash
dotnet test tests/Integration.Hub.Tests/Integration.Hub.Tests.csproj
```

No database or payroll API needed; expect `Passed!  - Failed: 0, Passed: 100`.
There is no solution file, so always name the project — a bare `dotnet test`
fails with MSB1003.

CI restores the test project alone — `dotnet restore` accepts one project
(two fail with **MSB1008**), and the test project pulls in the API through its
project reference — then builds and tests in Release. To run the CI sequence
locally:

```bash
dotnet restore tests/Integration.Hub.Tests/Integration.Hub.Tests.csproj
dotnet build tests/Integration.Hub.Tests/Integration.Hub.Tests.csproj --configuration Release --no-restore
dotnet test tests/Integration.Hub.Tests/Integration.Hub.Tests.csproj --configuration Release --no-build
```

### 8. Stop and reset

- **Service** (`dotnet run` or `docker run`): `Ctrl+C`. The container was
  started with `--rm`, so nothing is left behind.
- **Postgres, option A**: `docker stop ftpay-postgres`, and
  `docker start ftpay-postgres` to bring it back. To wipe it:
  `docker rm -f -v ftpay-postgres`, then repeat step 4.
- **Payroll API stack, option B**: in `national-insurance`, `docker compose down`;
  `docker compose down -v` also deletes its database volume.
- **Only the hub's data**: drop its schema; the next boot re-creates it. With
  option B, use the container name `payroll-postgres`.

  ```bash
  docker exec ftpay-postgres psql -U payroll -d payroll -c "DROP SCHEMA integration CASCADE;"
  ```

### 9. Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Every secured call returns `401 {"detail":"Authentication required"}`, although login worked | The token was not signed with the hub's `PlatformAuth:SecretKey`; it must equal the payroll API's `APP_SECRET_KEY`. Also check the token's age — access tokens expire after 30 minutes (the payroll API's `JWT_ACCESS_TOKEN_EXPIRE_MINUTES`), so log in again — and that you sent `access_token`, not `refresh_token`, which is refused here |
| Start-up fails with `PlatformAuth:SecretKey must be set and at least 32 characters` | The secret is empty or shorter than 32 characters |
| Start-up fails with `Npgsql.NpgsqlException: Failed to connect to 127.0.0.1:5432` | Postgres is not running, or not at that host and port. Migrations run before the hub starts listening, so nothing answers on 8082 at all. If Postgres goes away later, `/api/v1/health/ready` returns `503 {"detail":"Database is not reachable"}` while `/api/v1/health` stays `200`, and the dispatcher logs `dispatcher.tick_failed` each interval |
| A `DATABASE_URL` you set has no effect | `ConnectionStrings:Postgres` is also set — in the environment or `appsettings.Development.json` — and takes precedence (step 3). Remove it, or put the URL there instead |
| `Failed to bind to address http://127.0.0.1:8082: address already in use`, or the hub is on `http://localhost:5000` and `/api/v1/meta` says `production` | Another process holds the port: choose another with `-- --urls` (step 5). Port 5000 and `production` mean the launch profile was not used (`--no-launch-profile`, or the built DLL was started directly); run `dotnet run --project src/Integration.Hub.Api`. If a native Postgres already has 5432, publish the container as `-p 5433:5432` and put `Port=5433` in `ConnectionStrings__Postgres` |
| Deliveries say `Simulated delivery to …` when you expected a real one, or `bash: Secrets__…: command not found` | No secret resolves for the connection's `credential_reference` — the name after `Secrets__` must match it exactly. In Git Bash set it with `env '…=…'` (step 3). With `Connectors__SimulateWhenUnconfigured=false` the same case fails instead, with `No secret is configured for credential reference '…'` |

Design notes — the outbox, payload redaction, testing against an echo server —
are in [`docs/local-development.md`](docs/local-development.md).

## Layout

```
src/Integration.Hub.Api/
  Platform/       auth, request pipeline, migrator, idempotency  (shared, verbatim, with hmrc-rti-service)
  Domain/         connections, events, attempts, delivery policy
  Infrastructure/ EF Core context, connectors, secret resolver
  Application/    connection + outbox service, background dispatcher
  Endpoints/      minimal-API route definitions
migrations/       ordered SQL, applied on boot
tests/            112 unit tests, no database required
```

The test count above is collected cases, not test methods — `[Theory]` rows
count individually, which is what the runner reports. Reproduce it with:

```bash
dotnet test tests/Integration.Hub.Tests --list-tests
```

Quote that number rather than a remembered one. This figure was documented as
23, then 72, then 100, then 112, and was wrong each time within a sprint of being written — not
because anyone estimated, but because later tickets added tests and nobody came
back to the README.
