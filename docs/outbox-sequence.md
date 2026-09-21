# Sequence: posting a payroll journal through the outbox to accounting

The event is recorded first and delivered later by the background dispatcher, so
a slow or down vendor never blocks a pay run. Each step is numbered and names
the service that performs it. The platform-wide topology is in
`hmrc-rti-service/docs/architecture-diagrams.md`.

```mermaid
sequenceDiagram
    autonumber
    participant PAPI as Payroll API
    participant API as integration-hub (API)
    participant PG as PostgreSQL (integration schema)
    participant DISP as integration-hub (DeliveryDispatcher)
    participant SEC as Secret store
    participant ACC as Accounting vendor

    PAPI->>API: 1. POST /api/v1/integrations/events (connectionId, ledger.journal, dedupeKey, payload)
    API->>PG: 2. Look up dedupeKey per connection; if found, return original event
    API->>PG: 3. Insert event as Pending (NextAttemptAt = now)
    API-->>PAPI: 4. 202 Accepted (recorded, not delivered)
    loop every Connectors:DispatchIntervalSeconds (default 15)
        DISP->>PG: 5. Superuser session; select due Pending/Failed events (batch)
        DISP->>PG: 6. Claim: conditional UPDATE to Delivering (rows affected must be 1)
        DISP->>PG: 7. Load connection; Abandon if missing or Disabled
        DISP->>SEC: 8. Resolve secret for tenant + credential_reference
        SEC-->>DISP: 9. Secret
        DISP->>ACC: 10. POST {baseUrl}/ledger/journal (Bearer, X-Payroll-Signature, X-Payroll-Timestamp, Idempotency-Key)
        ACC-->>DISP: 11. 2xx / permanent 4xx / 401, 403, 408, 429, 5xx, transport error
        DISP->>PG: 12. Set Delivered, Abandoned, or Failed with backoff (1,2,4,8,16,30 min; 6 attempts); append redacted delivery_attempt
    end
```

With no secret configured and `Connectors:SimulateWhenUnconfigured` true, steps 8
to 11 are replaced by a logged simulated delivery.
