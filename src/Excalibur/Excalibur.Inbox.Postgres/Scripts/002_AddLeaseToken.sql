-- Stop all inbox writers before applying this migration and deploying the new provider.
-- Existing live leases retain their expiry and remain exclusive until it passes.
-- Customize the schema/table name if the store does not use the default table.
ALTER TABLE public.inbox_messages ADD COLUMN IF NOT EXISTS lease_token VARCHAR(32) NULL;
