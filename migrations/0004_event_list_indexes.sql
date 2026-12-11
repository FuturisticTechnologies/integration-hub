-- Supports GET /integrations/events: keyset paging (created_at, id) newest first,
-- with optional event_type filter. The dedupe_key filter is already served by
-- ix_integration_events_dedupe (tenant_id, connection_id, dedupe_key).
CREATE INDEX IF NOT EXISTS ix_integration_events_list
    ON integration.integration_events (tenant_id, connection_id, created_at DESC, id DESC);

CREATE INDEX IF NOT EXISTS ix_integration_events_type
    ON integration.integration_events (tenant_id, connection_id, event_type, created_at DESC);
