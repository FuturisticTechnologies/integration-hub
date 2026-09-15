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

Same rules as the RTI service: .NET 10 SDK, migrations applied on boot, the
`APP_SECRET_KEY` must match the Python API or every request is a 401.
`ConnectionStrings__Postgres`, when set, takes precedence over `DATABASE_URL`
(it is what Azure sets); with neither, the hub uses `localhost:5432/payroll`.

## 2. Tests

```bash
dotnet test tests/Integration.Hub.Tests/Integration.Hub.Tests.csproj
```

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
Pending ──attempt──> Delivered
   │                     ▲
   │                     │
   └──> Failed ──retry───┘
          │
          └──> Abandoned   (attempt ceiling, or permanent failure)
```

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

## 7. Testing against a fake vendor

No real vendor credentials are needed locally. Point a connection at any HTTP
endpoint that echoes requests:

```bash
docker run -d -p 9090:8080 --name echo kennethreitz/httpbin
# then create a connection with base_url http://localhost:9090
```

Deliveries are HMAC-signed, so verify the signature header arrives rather than
assuming it does — replay protection is the part most likely to be silently
wrong, because a broken signature still produces a successful-looking 200 from
an echo server.

## 8. What is not yet verified

As with the RTI service: compiler- and unit-test verified only. Not yet run
against a real database or a real vendor endpoint. Tracked as M6-12.
