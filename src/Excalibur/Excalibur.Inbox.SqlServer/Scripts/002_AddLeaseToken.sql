-- Stop all inbox writers before applying this migration and deploying the new provider.
-- Existing live leases retain their expiry and remain exclusive until it passes.
-- Customize the schema/table name if the store does not use the default table.
IF COL_LENGTH(N'dbo.inbox_messages', N'LeaseToken') IS NULL
    ALTER TABLE [dbo].[inbox_messages]
        ADD LeaseToken VARCHAR(32) COLLATE Latin1_General_BIN2 NULL;
GO
