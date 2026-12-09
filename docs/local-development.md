# Local development — Integration hub

Owner: Platform Engineer (.NET).

Shares its platform layer — auth, tenancy, error envelope, idempotency, SQL
migrator — with `hmrc-rti-service`. The setup in that repository's
`docs/local-development.md` applies here too; this page covers what is specific
to the hub.

## 1. Running it

```bash
export DATABASE_URL="postgresql://payroll:payroll_dev_pwd@localhost:5432/payroll"
dotnet run --project src/Integration.Hub.Api      # http://localhost:8082, Development (launch profile)
```

Same rules as the RTI service (details in that repository's
`docs/local-development.md`):

- **.NET 10 SDK** (`dotnet --version` must report 10.x). The projects target
  `net10.0`; a `net8.0` build compiles but fails at startup with a
  missing-framework error.
- **Postgres must be running** — migrations are applied on boot. `DATABASE_URL`
  accepts the SQLAlchemy-style URL the Python API uses (including `+asyncpg`).
  `ConnectionStrings__Postgres`, when set, takes precedence (it is what Azure
  sets); with neither, the hub uses `localhost:5432/payroll`.
- **Shared secret.** Set `PlatformAuth__SecretKey` to the same value as the
  Python API's `APP_SECRET_KEY` (at least 32 characters), or every request is a
  401 that does not say why:

```bash
export PlatformAuth__SecretKey="$APP_SECRET_KEY"
```

### Getting a token — there is no second login

The hub has no login endpoint. Use the token the Python API issues:

```bash
TOKEN=$(curl -s -X POST http://localhost:8000/api/v1/auth/login   -H 'Content-Type: application/json'   -d '{"email":"admin@payrollfuturistic.co.uk","password":"Admin12345!"}'   | python -c 'import sys,json; print(json.load(sys.stdin)["access_token"])')

curl http://localhost:8082/api/v1/meta -H "Authorization: Bearer $TOKEN"
```

Access tokens expire after 30 minutes; log in again on a 401.

### Port map

| Service | Port |
|---|---|
| Payroll API (Python) | 8000 |
| HMRC RTI service | 8081 |
| Integration hub | 8082 |
| Frontend | 4200 |

## 2. Tests

```bash
dotnet test tests/Integration.Hub.Tests/Integration.Hub.Tests.csproj
```

There is no solution file, so `dotnet test` with no argument fails with
MSB1003. Always give the project path.

No database needed. The delivery policy, metrics and payload redaction are all
pure functions, deliberately — the dispatcher is the hardest thing here to
reason about, so as much of its decision-making as possible lives outside the
part that talks to a database.

## 3. The outbox, and why delivery is never inline

An event is **recorded first** and delivered later by the background
dispatcher. Nothing in a pay run waits on a vendor.

That is not a performance optimisation. A vendor being slow or down is their
problem; an employer's payroll deadline is not negotiable. If delivery were
inline, an accounting integration timing out would block a pay run from
committing — which would mean an outage at a third party could stop people
being paid.

## 4. Delivery lifecycle

```
Pending ──> Delivering ──> Delivered              (terminal)
   ▲             ├────────> Failed ──(backoff)──> Delivering
   │             └────────> Abandoned              (terminal, needs replay)
   └── replay ────────────────────┘
```

`Delivering` is the claim: a conditional `UPDATE` so two dispatcher instances
cannot deliver the same event. An event stuck there for 15 minutes is treated
as interrupted and picked up again. A 4xx that is not 401/403/408/429 is a
permanent failure and goes straight to `Abandoned`; replaying an unchanged
malformed payload only delays someone noticing.

Backoff is exponential and capped: **1, 2, 4, 8, 16, 30 minutes**, ceiling of 6
attempts. Capped because a vendor that has been down for half an hour is an
incident someone should look at, not something to keep quietly retrying into
next week.

`Failed` and `Pending` are both still in flight. Only `Abandoned` is terminal
on the failure side — that distinction matters when reading
`DeliveryMetrics.Summarise`, which counts them differently on purpose.

## 5. Connections hold a reference, never a secret

`integration_connections.credential_reference` is a **lookup key**, not a token.
The secret lives in the secret store; the database holds the pointer.

A database dump is therefore not a credential leak, which is a materially
different statement to make in the DPIA than "credentials are encrypted at
rest". Do not add a column that holds the secret itself, however convenient it
looks during local development.

## 6. Evidence is redacted before it is written

`delivery_attempts` is append-only and retained for seven years. There is no
code path that can go back and remove a row — that is what makes it evidence.

Which is exactly why nothing sensitive may enter it. Run outbound payloads and
headers through `PayloadRedaction` before recording an attempt:

```csharp
var safePayload = PayloadRedaction.RedactJson(request.Payload);
var safeHeaders = PayloadRedaction.RedactHeaders(request.Headers);
```

Over-masking is the intended failure direction. Losing a field a support
engineer wanted is recoverable; a vendor API key in a seven-year record is not.

## 7. A full delivery cycle with no vendor account

With no secret configured, `Connectors:SimulateWhenUnconfigured` (default
`true`) makes the dispatcher log a simulated delivery and mark it `Delivered`.
That proves the outbox, not the HTTP path. To exercise the real path, run a
local echo server and give the connection a secret.

**1. Echo server** — accepts a POST on any path, prints what it received and
replies 200. (httpbin is no use here: it has no `/ledger/journal` or `/ping`
route, so it answers 404, which is a permanent failure and lands in
`Abandoned`.) Save as `echo.py` outside the repo and run `python echo.py`:

```python
from http.server import BaseHTTPRequestHandler, HTTPServer

class H(BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        print(self.path, dict(self.headers), body.decode(), sep="
", end="

")
        self.send_response(200); self.end_headers(); self.wfile.write(b"ok")

HTTPServer(("", 9090), H).serve_forever()
```

**2. Token.** Get an access token from the payroll API (or mint an HS256 token
with `PlatformAuth:SecretKey` carrying `tenants:manage`) and export it as
`$TOKEN`. Requests without one are a 401.

**3. Create a connection** pointing at the echo server:

```bash
curl -X POST http://localhost:8082/api/v1/integrations/connections   -H "Authorization: Bearer $TOKEN" -H "Idempotency-Key: c1" -H "Content-Type: application/json"   -d '{"kind":"Accounting","vendor":"echo","displayName":"Local echo","baseUrl":"http://localhost:9090","credentialReference":"echo"}'
```

**4. Give it a secret** so deliveries are real. The key is
`Secrets:<tenant_id>:<credential_reference>`; use the tenant id from the
connection response, then restart the hub:

```bash
export Secrets__<tenant_id>__echo="local-dev-secret"
```

**5. Enqueue an event** (returns 202; `eventType` `ledger.journal` is posted to
`/ledger/journal`):

```bash
curl -X POST http://localhost:8082/api/v1/integrations/events   -H "Authorization: Bearer $TOKEN" -H "Idempotency-Key: e1" -H "Content-Type: application/json"   -d '{"connectionId":"<id>","eventType":"ledger.journal","dedupeKey":"run-2026-01","payload":{"total":1000,"apiKey":"should-be-masked"}}'
```

Within `DispatchIntervalSeconds` (15) the echo server prints the request.
Check that `X-Payroll-Signature` and `X-Payroll-Timestamp` arrived, then
`GET /events/<id>` should show `Delivered` and `GET /events/<id>/attempts`
one attempt with `apiKey` masked.

**6. Watch the failure path.** Stop the echo server and enqueue a new event
with a different `dedupeKey`: the attempt fails, the event goes `Failed` with
`nextAttemptAt` one minute out, and still counts as in flight. Restart the
server and it delivers on the next retry. To see `Abandoned`, make the server
answer 400 (permanent) or let all six attempts fail, then
`POST /events/<id>/replay` to re-queue it.

Deliveries are HMAC-signed, so verify the signature header arrives rather than
assuming it does: a broken signature still gets a successful-looking 200 from
an echo server.

## 8. What is not yet verified

As with the RTI service: compiler- and unit-test verified only. Not yet run
against a real database or a real vendor endpoint. Tracked as M6-12.

`scripts/verify-dispatch.sh` enqueues an event and polls until the dispatcher marks it `Delivered` (SNOV-414).
