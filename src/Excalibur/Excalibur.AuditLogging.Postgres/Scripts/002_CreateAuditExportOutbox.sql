-- Durable audit export outbox for Excalibur.AuditLogging.Postgres.
-- One row per (audit event, registered exporter), written in the same transaction as the audit row and
-- removed when the exporter reports success. Rows with dead_lettered_at set are kept for inspection and are
-- never retried; to replay one, set dead_lettered_at = NULL and attempts = 0.
--
-- Idempotent: every statement guards with IF NOT EXISTS. Requires 001_CreateAuditSchema.sql (the "audit"
-- schema). If you override PostgresAuditOptions.SchemaName or AuditExportOptions.TableName, apply the same
-- overrides here.

CREATE TABLE IF NOT EXISTS "audit"."audit_export_outbox" (
    outbox_id         BIGSERIAL     NOT NULL PRIMARY KEY,
    event_id          TEXT          NOT NULL,
    exporter_name     VARCHAR(200)  NOT NULL,
    payload           TEXT          NOT NULL,
    attempts          INTEGER       NOT NULL DEFAULT 0,
    next_attempt_at   TIMESTAMPTZ   NOT NULL,
    lease_expires_at  TIMESTAMPTZ   NULL,
    claim_token       UUID          NULL,
    last_error        VARCHAR(2000) NULL,
    dead_lettered_at  TIMESTAMPTZ   NULL
);

-- Keyed by exporter so a poll seeks to the exporters this process has instead of walking past every live intent
-- for one it lacks. Dead-lettered intents are outside the index, so they never lengthen a poll's scan.
CREATE INDEX IF NOT EXISTS ix_audit_export_outbox_due
    ON "audit"."audit_export_outbox" (exporter_name, next_attempt_at)
    WHERE dead_lettered_at IS NULL;

-- Retention deletes an event's intents with the event.
CREATE INDEX IF NOT EXISTS ix_audit_export_outbox_event_id
    ON "audit"."audit_export_outbox" (event_id);
