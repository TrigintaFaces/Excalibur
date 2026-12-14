-- Stop all inbox and atomic outbox/inbox writers before applying this migration.
-- Apply before deploying the new binaries; mixed old/new writers are unsupported.
-- Existing records remain recovery-visible (None = 0); no outcome is inferred from retry counts.
-- Customize the schema/table name if the store does not use the default table.
IF COL_LENGTH(N'dbo.inbox_messages', N'RecoveryDisposition') IS NULL
    ALTER TABLE [dbo].[inbox_messages]
        ADD RecoveryDisposition INT NOT NULL CONSTRAINT DF_Inbox_RecoveryDisposition DEFAULT (0) WITH VALUES;
GO
