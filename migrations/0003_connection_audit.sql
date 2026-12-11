-- Append-only audit trail of connection changes (update, disable, enable).
CREATE TABLE IF NOT EXISTS integration.connection_audit (
    id                  uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id           uuid NOT NULL,
    connection_id       uuid NOT NULL
        REFERENCES integration.integration_connections (id) ON DELETE RESTRICT,
    action              varchar(16) NOT NULL,
    changes             jsonb NOT NULL DEFAULT '{}'::jsonb,
    changed_by_user_id  uuid NOT NULL,
    occurred_at         timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_connection_audit_connection
    ON integration.connection_audit (connection_id, occurred_at);

ALTER TABLE integration.connection_audit ENABLE ROW LEVEL SECURITY;
ALTER TABLE integration.connection_audit FORCE  ROW LEVEL SECURITY;

DROP POLICY IF EXISTS connection_audit_tenant_isolation ON integration.connection_audit;
CREATE POLICY connection_audit_tenant_isolation ON integration.connection_audit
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

REVOKE UPDATE, DELETE, TRUNCATE ON integration.connection_audit FROM PUBLIC;
