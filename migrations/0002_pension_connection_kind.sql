-- Allow pension scheme provider connections.
ALTER TABLE integration.integration_connections
    DROP CONSTRAINT IF EXISTS ck_integration_connections_kind;
ALTER TABLE integration.integration_connections
    ADD CONSTRAINT ck_integration_connections_kind
    CHECK (kind IN ('Hrms', 'Accounting', 'Pension'));
