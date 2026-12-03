-- Durable audit export outbox for Excalibur.AuditLogging.SqlServer.
-- One row per (audit event, registered exporter), written in the same transaction as the audit row and
-- removed when the exporter reports success. Rows with DeadLetteredAt set are kept for inspection and are
-- never retried; to replay one, set DeadLetteredAt = NULL and Attempts = 0.
-- Requires 001_CreateAuditSchema.sql (the [audit] schema). If you renamed the schema or set
-- SqlServerAuditExportOptions.TableName, edit the names below to match.
-- The filtered index needs QUOTED_IDENTIFIER ON, which sqlcmd defaults OFF.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[audit].[AuditExportOutbox]') AND type in (N'U'))
BEGIN
    CREATE TABLE [audit].[AuditExportOutbox] (
        [OutboxId] BIGINT IDENTITY(1,1) NOT NULL,
        [EventId] NVARCHAR(64) NOT NULL,
        [ExporterName] NVARCHAR(200) NOT NULL,
        [Payload] NVARCHAR(MAX) NOT NULL,
        [Attempts] INT NOT NULL CONSTRAINT [DF_AuditExportOutbox_Attempts] DEFAULT 0,
        [NextAttemptAt] DATETIMEOFFSET(7) NOT NULL,
        [LeaseExpiresAt] DATETIMEOFFSET(7) NULL,
        [ClaimToken] UNIQUEIDENTIFIER NULL,
        [LastError] NVARCHAR(2000) NULL,
        [DeadLetteredAt] DATETIMEOFFSET(7) NULL,
        CONSTRAINT [PK_AuditExportOutbox] PRIMARY KEY CLUSTERED ([OutboxId])
    );

    -- Dead-lettered intents are outside the index, so they never lengthen a poll's scan.
    CREATE INDEX [IX_AuditExportOutbox_Due]
        ON [audit].[AuditExportOutbox] ([NextAttemptAt])
        INCLUDE ([ExporterName], [LeaseExpiresAt], [Attempts])
        WHERE [DeadLetteredAt] IS NULL;

    -- Retention deletes an event's intents with the event.
    CREATE INDEX [IX_AuditExportOutbox_EventId]
        ON [audit].[AuditExportOutbox] ([EventId]);
END
