-- Stop all inbox and atomic outbox/inbox writers before applying this migration.
-- Apply before deploying the new binaries; mixed old/new writers are unsupported.
-- Existing records remain recovery-visible (None = 0); no outcome is inferred from retry counts.
-- Customize the schema/table name if the store does not use the default table.
ALTER TABLE public.inbox_messages
    ADD COLUMN IF NOT EXISTS recovery_disposition INTEGER NOT NULL DEFAULT 0;
