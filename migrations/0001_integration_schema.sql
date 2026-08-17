-- ---------------------------------------------------------------------------
-- integration schema - external HRMS and accounting connectivity (requirement 2.3)
--
-- Row-level security lives in the migration, using the same app.tenant_id /
-- app.is_superuser session variables the Python service sets, so all three
-- services share one tenant-isolation mechanism.
-- ---------------------------------------------------------------------------

CREATE SCHEMA IF NOT EXISTS integration;
CREATE EXTENSION IF NOT EXISTS "pgcrypto";

-- --------------------------------------------------------------------------
-- Connections
--
-- credential_reference is a LOOKUP KEY, never a secret. The secret lives in the
-- secret store, so a database dump is not a credential leak.
-- --------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS integration.integration_connections (
    id                    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id             uuid NOT NULL,
    kind                  varchar(16) NOT NULL,
    status                varchar(16) NOT NULL,
    vendor                varchar(64) NOT NULL,
    display_name          varchar(128) NOT NULL,
    base_url              varchar(512) NOT NULL,
    credential_reference  varchar(256) NOT NULL,
    settings              jsonb NOT NULL DEFAULT '{}'::jsonb,
    last_checked_at       timestamptz NULL,
    last_check_error      varchar(2000) NULL,
    created_by_user_id    uuid NOT NULL,
    created_at            timestamptz NOT NULL DEFAULT now(),
    updated_at            timestamptz NOT NULL DEFAULT now(),

    CONSTRAINT ck_integration_connections_kind
        CHECK (kind IN ('Hrms', 'Accounting')),
    CONSTRAINT ck_integration_connections_status
        CHECK (status IN ('Pending', 'Active', 'Unreachable', 'Disabled'))
);

CREATE UNIQUE INDEX IF NOT EXISTS ix_integration_connections_tenant_kind_vendor
    ON integration.integration_connections (tenant_id, kind, vendor);

-- --------------------------------------------------------------------------
-- Outbox events
-- --------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS integration.integration_events (
    id                  uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id           uuid NOT NULL,
    connection_id       uuid NOT NULL
        REFERENCES integration.integration_connections (id) ON DELETE RESTRICT,
    event_type          varchar(64) NOT NULL,
    status              varchar(16) NOT NULL,
    payload             jsonb NOT NULL DEFAULT '{}'::jsonb,
    dedupe_key          varchar(200) NOT NULL,
    attempts            integer NOT NULL DEFAULT 0,
    next_attempt_at     timestamptz NULL,
    last_error          varchar(2000) NULL,
    delivered_at        timestamptz NULL,
    created_by_user_id  uuid NOT NULL,
    created_at          timestamptz NOT NULL DEFAULT now(),
    updated_at          timestamptz NOT NULL DEFAULT now(),

    CONSTRAINT ck_integration_events_status
        CHECK (status IN ('Pending', 'Delivering', 'Delivered', 'Failed', 'Abandoned'))
);

-- The guarantee that one pay run cannot be posted to the same ledger twice,
-- however many times an upstream caller retries.
CREATE UNIQUE INDEX IF NOT EXISTS ix_integration_events_dedupe
    ON integration.integration_events (tenant_id, connection_id, dedupe_key);

-- Drives the dispatcher's "what is due now" scan.
CREATE INDEX IF NOT EXISTS ix_integration_events_due
    ON integration.integration_events (status, next_attempt_at)
    WHERE status IN ('Pending', 'Failed');

-- --------------------------------------------------------------------------
-- Append-only delivery attempts
-- --------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS integration.delivery_attempts (
    id                uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    event_id          uuid NOT NULL
        REFERENCES integration.integration_events (id) ON DELETE CASCADE,
    tenant_id         uuid NOT NULL,
    attempt_number    integer NOT NULL,
    http_status_code  integer NULL,
    succeeded         boolean NOT NULL DEFAULT false,
    detail            varchar(2000) NOT NULL,
    duration_ms       integer NOT NULL DEFAULT 0,
    occurred_at       timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_delivery_attempts_event
    ON integration.delivery_attempts (event_id, attempt_number);

-- --------------------------------------------------------------------------
-- Idempotency keys - same semantics as the Python app/core/idempotency.py
-- --------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS integration.idempotency_keys (
    id             uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    key            varchar(128) NOT NULL,
    method         varchar(10)  NOT NULL,
    path           varchar(255) NOT NULL,
    request_hash   varchar(64)  NOT NULL,
    status_code    integer NOT NULL DEFAULT 0,
    response_body  jsonb NOT NULL DEFAULT '{}'::jsonb,
    tenant_id      uuid NULL,
    created_at     timestamptz NOT NULL DEFAULT now(),

    CONSTRAINT uq_integration_idempotency_keys UNIQUE (key, method, path)
);

-- --------------------------------------------------------------------------
-- Row-level security
--
-- FORCE matters: without it the table owner bypasses its own policies, and the
-- migration role owns these tables.
-- --------------------------------------------------------------------------
ALTER TABLE integration.integration_connections ENABLE ROW LEVEL SECURITY;
ALTER TABLE integration.integration_connections FORCE  ROW LEVEL SECURITY;
ALTER TABLE integration.integration_events      ENABLE ROW LEVEL SECURITY;
ALTER TABLE integration.integration_events      FORCE  ROW LEVEL SECURITY;
ALTER TABLE integration.delivery_attempts       ENABLE ROW LEVEL SECURITY;
ALTER TABLE integration.delivery_attempts       FORCE  ROW LEVEL SECURITY;

DROP POLICY IF EXISTS integration_connections_tenant_isolation
    ON integration.integration_connections;
CREATE POLICY integration_connections_tenant_isolation
    ON integration.integration_connections
    USING (
        current_setting('app.is_superuser', true) = 'true'
        OR (
            current_setting('app.tenant_id', true) <> ''
            AND tenant_id::text = current_setting('app.tenant_id', true)
        )
    )
    WITH CHECK (
        current_setting('app.is_superuser', true) = 'true'
        OR (
            current_setting('app.tenant_id', true) <> ''
            AND tenant_id::text = current_setting('app.tenant_id', true)
        )
    );

DROP POLICY IF EXISTS integration_events_tenant_isolation ON integration.integration_events;
CREATE POLICY integration_events_tenant_isolation ON integration.integration_events
    USING (
        current_setting('app.is_superuser', true) = 'true'
        OR (
            current_setting('app.tenant_id', true) <> ''
            AND tenant_id::text = current_setting('app.tenant_id', true)
        )
    )
    WITH CHECK (
        current_setting('app.is_superuser', true) = 'true'
        OR (
            current_setting('app.tenant_id', true) <> ''
            AND tenant_id::text = current_setting('app.tenant_id', true)
        )
    );

DROP POLICY IF EXISTS delivery_attempts_tenant_isolation ON integration.delivery_attempts;
CREATE POLICY delivery_attempts_tenant_isolation ON integration.delivery_attempts
    USING (
        current_setting('app.is_superuser', true) = 'true'
        OR (
            current_setting('app.tenant_id', true) <> ''
            AND tenant_id::text = current_setting('app.tenant_id', true)
        )
    )
    WITH CHECK (
        current_setting('app.is_superuser', true) = 'true'
        OR (
            current_setting('app.tenant_id', true) <> ''
            AND tenant_id::text = current_setting('app.tenant_id', true)
        )
    );

-- --------------------------------------------------------------------------
-- Delivery attempts are evidence: insert and read only.
-- --------------------------------------------------------------------------
REVOKE UPDATE, DELETE, TRUNCATE ON integration.delivery_attempts FROM PUBLIC;
