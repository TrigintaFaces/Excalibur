-- SQL Server Schema for Excalibur.Outbox.SqlServer
-- Version: 1.0
--
-- Creates the tables required by the SQL Server outbox store, its transport delivery
-- records, and its dead letter queue. The store never creates these tables at runtime:
-- run this script against the target database before the first drain.
--
-- HOW TO RUN IT. This is plain T-SQL. Any client that understands the GO batch separator applies it
-- unchanged: sqlcmd, SSMS or Azure Data Studio in their ordinary mode, DbUp, Flyway, EF migrations, or
-- your own connection loop splitting the file on GO. There are no client meta-commands in it, so nothing
-- has to pre-process it first. GO itself is required and cannot be removed -- the upgrade blocks add a
-- column and then read it, which SQL Server rejects inside a single batch.
--
-- The object names below are the shipped defaults, and they must match the host configuration:
--
--     [dbo].[OutboxMessages]           SqlServerOutboxOptions.Tables.SchemaName / .OutboxTableName
--     [dbo].[OutboxSubmissions]       SqlServerOutboxOptions.Tables.SchemaName / .SubmissionReceiptsTableName
--     [dbo].[OutboxFence]              SqlServerOutboxOptions.Tables.SchemaName / .FenceTableName
--     [dbo].[OutboxMessageTransports]  SqlServerOutboxOptions.Tables.SchemaName / .TransportsTableName
--     [dbo].[DeadLetterQueue]          SqlServerDeadLetterQueueOptions.SchemaName / .TableName
--
-- TO USE DIFFERENT NAMES: set them in host configuration, and replace EVERY occurrence of the
-- corresponding name in this file in one pass. Replace all of them or none of them. The verification
-- block at the end of the script fails loudly if a rename was left half-done.
--
-- WHY THAT WARNING IS HERE. Every block below is guarded on whether its object already exists, so a
-- half-renamed script both creates and upgrades the WRONG table: the create guard looks for a name that
-- was not renamed, does not find it, and creates a SECOND, EMPTY table beside the real one. The upgrade
-- guard then finds that empty table and alters IT. The real table -- the one holding the rows, under the
-- configured name -- is never touched, and nothing reports a problem.
--
-- That failure is worse than a silent no-op because it MANUFACTURES EVIDENCE OF ITS OWN CORRECTNESS. A
-- later audit asking "does the tenant column exist?" is answered YES, from the wrong table. Row-level
-- security is installed by DDL that names tables, so a policy created against the empty decoy SUCCEEDS
-- while the table holding the actual rows carries no policy at all. The verification block at the end of
-- this script exists to turn that silence into an error.
--
-- The script can be rerun without resetting receipt expiry history. An earlier
-- prepared-receipt protocol without durable expiry history is rejected; use a fresh
-- receipt estate for this greenfield protocol, not an inferred history migration.

-- Computed-column indexes require these session settings, regardless of client defaults.
-- In particular, ODBC sqlcmd starts with QUOTED_IDENTIFIER OFF unless explicitly configured.
SET XACT_ABORT ON;
SET NUMERIC_ROUNDABORT OFF;
SET ANSI_PADDING, ANSI_WARNINGS, CONCAT_NULL_YIELDS_NULL, ARITHABORT, QUOTED_IDENTIFIER, ANSI_NULLS ON;
GO

-- ---------------------------------------------------------------------------
-- Outbox messages
-- ---------------------------------------------------------------------------
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessages]') AND type = N'U')
BEGIN
    CREATE TABLE [dbo].[OutboxMessages] (
        Id                NVARCHAR(255)    NOT NULL PRIMARY KEY,
        MessageType       NVARCHAR(500)    NOT NULL,
        Payload           VARBINARY(MAX)   NOT NULL,
        Headers           NVARCHAR(MAX)    NULL,
        Destination       NVARCHAR(255)    NOT NULL,
        CreatedAt         DATETIMEOFFSET   NOT NULL DEFAULT SYSDATETIMEOFFSET(),
        ScheduledAt       DATETIMEOFFSET   NULL,
        SentAt            DATETIMEOFFSET   NULL,
        Status            INT              NOT NULL DEFAULT 0,
        RetryCount        INT              NOT NULL DEFAULT 0,
        DeliveryCount     INT              NOT NULL DEFAULT 0,
        LastError         NVARCHAR(MAX)    NULL,
        LastAttemptAt     DATETIMEOFFSET   NULL,
        CorrelationId     NVARCHAR(255)    NULL,
        CausationId       NVARCHAR(255)    NULL,
        TenantId          NVARCHAR(64) COLLATE Latin1_General_BIN2    NOT NULL DEFAULT '__untenanted__',
        Priority          INT              NOT NULL DEFAULT 0,
        TargetTransports  NVARCHAR(MAX)    NULL,
        IsMultiTransport  BIT              NOT NULL DEFAULT 0,
        LeasedAt          DATETIMEOFFSET   NULL,
        LeasedBy          NVARCHAR(255)    NULL,
        PartitionKey      NVARCHAR(256)    NULL,
        GroupKey          NVARCHAR(256)    NULL,
        SequenceNumber    BIGINT           NOT NULL DEFAULT 0,
        NextAttemptAt     DATETIMEOFFSET   NULL,
        FencingToken      BIGINT           NULL
    );
END
GO

-- ---------------------------------------------------------------------------
-- Additive upgrade, for a table created by an earlier version
-- ---------------------------------------------------------------------------
-- The CREATE above is guarded on the table's existence, so against a table that already exists it
-- does nothing -- which is not the same as leaving that table in the CURRENT shape. A database
-- provisioned before a column existed still lacks it, and the drain fails with Msg 207 (invalid
-- column name) on its first poll. The indexes further down name some of these columns too, so they
-- would fail the same way before the store ever ran.
--
-- This enumerates EVERY column the table declares rather than only the ones that arrived most
-- recently. Which columns a given database already has depends on the version it was provisioned
-- under, and enumerating all of them is what makes the outcome independent of that. COL_LENGTH
-- returns NULL for a column that does not exist, so each statement is a no-op on a converged
-- database and the whole block is safe to re-run.
--
-- Id, MessageType, Payload and Destination are deliberately absent. All four are NOT NULL with no
-- default, so ADD would fail outright against a table that has rows -- and all four have existed
-- since this table's first revision, so a table missing one is not an earlier outbox but a name
-- collision with something else. Failing loudly is the right outcome for that.
--
-- TenantId arrives NOT NULL carrying the reserved untenanted key as its default, so existing rows
-- are anchored to that key by the ADD itself. The tightening block below then finds the column
-- already non-nullable and does nothing, which is correct: it exists for the DIFFERENT case of a
-- database whose TenantId is present but nullable.
--
-- Defaults are named rather than left to an auto-generated constraint name, so a later script can
-- address them and two databases upgraded on different days carry the same schema.
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'Headers') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD Headers NVARCHAR(MAX)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'CreatedAt') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD CreatedAt DATETIMEOFFSET NOT NULL CONSTRAINT DF_OutboxMessages_CreatedAt DEFAULT SYSDATETIMEOFFSET();
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'ScheduledAt') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD ScheduledAt DATETIMEOFFSET NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'SentAt') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD SentAt DATETIMEOFFSET NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'Status') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD Status INT            NOT NULL CONSTRAINT DF_OutboxMessages_Status DEFAULT 0;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'RetryCount') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD RetryCount INT            NOT NULL CONSTRAINT DF_OutboxMessages_RetryCount DEFAULT 0;
-- Claims taken, incremented by every claim; read against OutboxDeliveryOptions.MaxDeliveryCount.
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'DeliveryCount') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD DeliveryCount INT         NOT NULL CONSTRAINT DF_OutboxMessages_DeliveryCount DEFAULT 0;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'LastError') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD LastError NVARCHAR(MAX)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'LastAttemptAt') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD LastAttemptAt DATETIMEOFFSET NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'CorrelationId') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD CorrelationId NVARCHAR(255)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'CausationId') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD CausationId NVARCHAR(255)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'TenantId') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL CONSTRAINT DF_OutboxMessages_TenantId DEFAULT '__untenanted__';
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'Priority') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD Priority INT            NOT NULL CONSTRAINT DF_OutboxMessages_Priority DEFAULT 0;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'TargetTransports') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD TargetTransports NVARCHAR(MAX)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'IsMultiTransport') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD IsMultiTransport BIT            NOT NULL CONSTRAINT DF_OutboxMessages_IsMultiTransport DEFAULT 0;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'LeasedAt') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD LeasedAt DATETIMEOFFSET NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'LeasedBy') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD LeasedBy NVARCHAR(255)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'PartitionKey') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD PartitionKey NVARCHAR(256)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'GroupKey') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD GroupKey NVARCHAR(256)  NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'SequenceNumber') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD SequenceNumber BIGINT         NOT NULL CONSTRAINT DF_OutboxMessages_SequenceNumber DEFAULT 0;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'NextAttemptAt') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD NextAttemptAt DATETIMEOFFSET NULL;
IF COL_LENGTH(N'[dbo].[OutboxMessages]', N'FencingToken') IS NULL
    ALTER TABLE [dbo].[OutboxMessages] ADD FencingToken BIGINT         NULL;
GO

-- Additive upgrade for databases created while TenantId was nullable. A NULL tenant is an
-- un-tenanted row that no tenant-scoped predicate can match and no scoped read can see, so it
-- is unreachable data rather than shared data. The framework never emits NULL: an unscoped
-- write binds the reserved '__untenanted__' sentinel, which is a concrete term. Existing NULLs
-- are therefore backfilled to that same sentinel before the column is tightened, so the
-- upgrade is value-preserving and the tightening cannot fail on legacy rows.
IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessages]') AND type = N'U')
   AND EXISTS (SELECT * FROM sys.columns
               WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessages]')
                 AND name = N'TenantId' AND is_nullable = 1)
BEGIN
    UPDATE [dbo].[OutboxMessages] SET TenantId = '__untenanted__' WHERE TenantId IS NULL;
    ALTER TABLE [dbo].[OutboxMessages] ALTER COLUMN TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL;
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessages]') AND name = N'IX_OutboxMessages_Status_CreatedAt')
BEGIN
    CREATE NONCLUSTERED INDEX IX_OutboxMessages_Status_CreatedAt
        ON [dbo].[OutboxMessages] (Status, CreatedAt);
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessages]') AND name = N'IX_OutboxMessages_Claim')
BEGIN
    CREATE NONCLUSTERED INDEX IX_OutboxMessages_Claim
        ON [dbo].[OutboxMessages] (Status, NextAttemptAt, PartitionKey, SequenceNumber);
END
GO

-- ---------------------------------------------------------------------------
-- Durable leadership-fence control table
-- ---------------------------------------------------------------------------
-- Holds ONE row per outbox table (keyed by the qualified outbox table name) recording the highest
-- leadership fencing token ever accepted — the durable high-water mark. It is deliberately SEPARATE
-- from OutboxMessages so that routine cleanup (which DELETEs sent, token-bearing message rows) can
-- never lower the recorded high-water. A superseded leader's stale token is therefore still rejected
-- after cleanup has purged the rows that carried the tokens. Cleanup MUST NOT reference this table.
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[OutboxFence]') AND type = N'U')
BEGIN
    CREATE TABLE [dbo].[OutboxFence] (
        OutboxTable     NVARCHAR(512)  NOT NULL PRIMARY KEY,
        HighWaterToken  BIGINT         NOT NULL
    );
END
GO

-- ---------------------------------------------------------------------------
-- Per-transport delivery records (multi-transport fan-out)
-- ---------------------------------------------------------------------------
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessageTransports]') AND type = N'U')
BEGIN
    CREATE TABLE [dbo].[OutboxMessageTransports] (
        Id                 NVARCHAR(255)   NOT NULL PRIMARY KEY,
        MessageId          NVARCHAR(255)   NOT NULL,
        TransportName      NVARCHAR(255)   NOT NULL,
        Destination        NVARCHAR(255)   NULL,
        Status             INT             NOT NULL DEFAULT 0,
        CreatedAt          DATETIMEOFFSET  NOT NULL DEFAULT SYSDATETIMEOFFSET(),
        AttemptedAt        DATETIMEOFFSET  NULL,
        SentAt             DATETIMEOFFSET  NULL,
        RetryCount         INT             NOT NULL DEFAULT 0,
        LastError          NVARCHAR(MAX)   NULL,
        TransportMetadata  NVARCHAR(MAX)   NULL,
        -- The transport row carries its parent's tenant explicitly rather than inheriting it through
        -- MessageId. Without this column no tenant predicate is expressible on this table at all: every
        -- operational sweep, retry query and delivery audit is cross-tenant by construction -- not because a
        -- WHERE clause was forgotten, but because there is nothing to put in one.
        TenantId           NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL DEFAULT '__untenanted__',
        CONSTRAINT FK_OutboxMessageTransports_OutboxMessages
            FOREIGN KEY (MessageId) REFERENCES [dbo].[OutboxMessages](Id)
    );
END
GO

-- ---------------------------------------------------------------------------
-- Dead letter queue (SqlServerDeadLetterQueue)
-- ---------------------------------------------------------------------------
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]') AND type = N'U')
BEGIN
    CREATE TABLE [dbo].[DeadLetterQueue] (
        -- UNIQUEIDENTIFIER, not NVARCHAR: the enqueue path mints the id as a GUID and every read binds it
        -- back as one, so a string column makes the store unable to read back what it writes. The column
        -- type is the contract with the reader -- keep them in lockstep.
        Id                     UNIQUEIDENTIFIER NOT NULL,
        -- Originating tenant, carried as provenance so a replay re-enters the SAME tenant. NOT NULL and a
        -- component of the primary key: an untenanted entry stores the reserved '__untenanted__' sentinel,
        -- never NULL, so the key stays intact and the untenanted partition never collides with a real
        -- tenant. No default -- the enqueue path always supplies the value.
        TenantId               NVARCHAR(64) COLLATE Latin1_General_BIN2   NOT NULL,
        MessageType            NVARCHAR(500)   NOT NULL,
        Payload                VARBINARY(MAX)  NOT NULL,
        Reason                 INT             NOT NULL,
        ExceptionMessage       NVARCHAR(MAX)   NULL,
        ExceptionStackTrace    NVARCHAR(MAX)   NULL,
        EnqueuedAt             DATETIMEOFFSET  NOT NULL DEFAULT SYSDATETIMEOFFSET(),
        OriginalAttempts       INT             NOT NULL DEFAULT 0,
        Metadata               NVARCHAR(MAX)   NULL,
        CorrelationId          NVARCHAR(255)   NULL,
        CausationId            NVARCHAR(255)   NULL,
        SourceQueue            NVARCHAR(255)   NULL,
        IsReplayed             BIT             NOT NULL DEFAULT 0,
        ReplayedAt             DATETIMEOFFSET  NULL,
        TenantIdLength AS DATALENGTH(TenantId) PERSISTED,
        CONSTRAINT PK_DeadLetterQueue PRIMARY KEY (Id, TenantId, TenantIdLength)
    );
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]') AND name = N'IX_DeadLetterQueue_EnqueuedAt')
BEGIN
    CREATE NONCLUSTERED INDEX IX_DeadLetterQueue_EnqueuedAt
        ON [dbo].[DeadLetterQueue] (EnqueuedAt);
END
GO

-- ---------------------------------------------------------------------------
-- Re-collate an already-migrated install
-- ---------------------------------------------------------------------------
-- The tightening block above is guarded on is_nullable = 1, so it does nothing for a consumer who
-- already ran it. That install has TenantId NOT NULL in the server's default collation -- typically
-- case-INSENSITIVE. Those are the installs that have already adopted multi-tenancy, so they are the
-- only ones holding more than one tenant's rows, and therefore the only ones that can leak:
-- 'Acme' matches 'acme' and the tenant predicate fails OPEN.
--
-- Guarded on the COLLATION, not on nullability, so it reaches exactly that population and is a
-- no-op afterwards (and on a fresh install, created pinned above).
IF EXISTS (SELECT * FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessages]')
             AND name = N'TenantId'
             AND collation_name <> N'Latin1_General_BIN2')
BEGIN
    -- TenantId participates in no index on this table, so it alters in place.
    ALTER TABLE [dbo].[OutboxMessages]
        ALTER COLUMN TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL;
END
GO

-- Same treatment for the dead-letter table, where TenantId IS part of the primary key and the
-- key must therefore be dropped and rebuilt around the alter. Run with the processor stopped.
--
-- Include already-BIN2 installations with the old key: SQL equality pads trailing spaces even
-- under binary collation. The persisted byte length keeps those tenant identities independent.
-- The key, computed column and tenant column change in one transaction. Any incompatible data
-- or dependent custom index leaves the original schema intact and reports the deployment failure.
IF EXISTS (SELECT * FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]')
             AND name = N'TenantId'
             AND (collation_name <> N'Latin1_General_BIN2' OR system_type_id <> 231 OR max_length <> 128 OR is_nullable = 1))
   OR NOT EXISTS (SELECT * FROM sys.computed_columns
                  WHERE object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]')
                    AND name COLLATE Latin1_General_BIN2 = N'TenantIdLength'
                    AND is_persisted = 1 AND system_type_id = 56
                    AND definition COLLATE Latin1_General_BIN2 = N'(datalength([TenantId]))')
   OR 3 <> (SELECT COUNT(*) FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]') AND i.is_primary_key = 1
              AND ic.key_ordinal > 0 AND c.name COLLATE Latin1_General_BIN2 IN (N'Id', N'TenantId', N'TenantIdLength'))
   OR 3 <> (SELECT COUNT(*) FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]') AND i.is_primary_key = 1 AND ic.key_ordinal > 0)
BEGIN
    BEGIN TRANSACTION;

    BEGIN TRY
        IF EXISTS (SELECT * FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]') AND name = N'TenantIdLength')
           AND NOT EXISTS (SELECT * FROM sys.computed_columns
                           WHERE object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]')
                             AND name COLLATE Latin1_General_BIN2 = N'TenantIdLength'
                             AND is_persisted = 1 AND system_type_id = 56
                             AND definition COLLATE Latin1_General_BIN2 = N'(datalength([TenantId]))')
        BEGIN
            THROW 51000, '[dbo].[DeadLetterQueue].TenantIdLength must be the shipped persisted DATALENGTH(TenantId) expression.', 1;
        END;

        IF EXISTS (SELECT * FROM sys.key_constraints
                   WHERE parent_object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]')
                     AND name = N'PK_DeadLetterQueue' AND type = N'PK')
        BEGIN
            ALTER TABLE [dbo].[DeadLetterQueue] DROP CONSTRAINT PK_DeadLetterQueue;
        END

        IF EXISTS (SELECT * FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[dbo].[DeadLetterQueue]') AND name = N'TenantIdLength')
        BEGIN
            ALTER TABLE [dbo].[DeadLetterQueue] DROP COLUMN TenantIdLength;
        END

        ALTER TABLE [dbo].[DeadLetterQueue]
            ALTER COLUMN TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL;

        ALTER TABLE [dbo].[DeadLetterQueue]
            ADD TenantIdLength AS DATALENGTH(TenantId) PERSISTED NOT NULL;

        ALTER TABLE [dbo].[DeadLetterQueue]
            ADD CONSTRAINT PK_DeadLetterQueue PRIMARY KEY (Id, TenantId, TenantIdLength);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        -- The table keeps the key and the collation it had. Re-raise rather than swallowing: the
        -- unpinned column this block failed to fix is the case-insensitive tenant match that
        -- lets one tenant read another's dead letters, and that must not be reported as done.
        IF XACT_STATE() <> 0
        BEGIN
            ROLLBACK TRANSACTION;
        END;

        THROW;
    END CATCH
END
GO

-- ---------------------------------------------------------------------------
-- Upgrade: give an existing transports table its own tenant term
-- ---------------------------------------------------------------------------
-- The CREATE above is guarded on the table being absent, so an existing install never receives this
-- column from it. Existing rows are anchored to the reserved sentinel: their tenant is recoverable from
-- the parent message, and the two-step cleanup deletes transports before messages, so the parent is
-- still present when this runs.
IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessageTransports]') AND type = N'U')
   AND NOT EXISTS (SELECT * FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessageTransports]') AND name = N'TenantId')
BEGIN
    ALTER TABLE [dbo].[OutboxMessageTransports]
        ADD TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL
            CONSTRAINT DF_OutboxMessageTransports_TenantId DEFAULT '__untenanted__';

    -- Recover each existing row's real tenant from its parent while the parent still exists.
    UPDATE t
       SET t.TenantId = m.TenantId
      FROM [dbo].[OutboxMessageTransports] t
      JOIN [dbo].[OutboxMessages] m ON m.Id = t.MessageId;
END
GO

-- Re-collate an already-added transports tenant column (see the notes on the sibling tables).
IF EXISTS (SELECT * FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessageTransports]')
             AND name = N'TenantId'
             AND collation_name <> N'Latin1_General_BIN2')
BEGIN
    ALTER TABLE [dbo].[OutboxMessageTransports]
        ALTER COLUMN TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL;
END
GO

-- ---------------------------------------------------------------------------
-- Repair transport rows stranded with the untenanted sentinel
-- ---------------------------------------------------------------------------
-- The parent-recovery UPDATE above lives inside the "column does not yet exist" guard, so it runs
-- exactly once — at the moment the column is added — and never again. Any transport row written
-- AFTER that point by a writer which does not supply the tenant takes the column DEFAULT and is
-- never revisited: the recovery that would have fixed it has already run.
--
-- That window is real and it has occurred: the column shipped before the insert path was updated to
-- write the term, so rows created in between claim the untenanted partition while their parent
-- message belongs to a real tenant.
--
-- This block is guarded on the DATA rather than on the schema, so it repairs that window whenever it
-- is run and is a no-op once clean. It is deliberately conservative: it only touches rows whose
-- parent carries a REAL tenant, so a genuinely untenanted row — parent and child both holding the
-- sentinel — is left alone. Untenanted is a legitimate partition, not a defect to be repaired away.
IF EXISTS (SELECT * FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[dbo].[OutboxMessageTransports]') AND name = N'TenantId')
BEGIN
    UPDATE t
       SET t.TenantId = m.TenantId
      FROM [dbo].[OutboxMessageTransports] t
      JOIN [dbo].[OutboxMessages] m ON m.Id = t.MessageId
     WHERE t.TenantId = '__untenanted__'
       AND DATALENGTH(t.TenantId) = DATALENGTH(N'__untenanted__')
       AND CONVERT(VARBINARY(128), t.TenantId) = CONVERT(VARBINARY(128), N'__untenanted__')
       AND NOT (m.TenantId = N'__untenanted__'
                AND DATALENGTH(m.TenantId) = DATALENGTH(N'__untenanted__')
                AND CONVERT(VARBINARY(128), m.TenantId) = CONVERT(VARBINARY(128), N'__untenanted__'));
END
GO

-- Immutable evidence for ordinary prepared submissions. RecordKind=0 is the one
-- durable expiry floor; RecordKind=1 rows are receipts. Keeping both in one table
-- prevents configuration aliases from splitting their expiry history.
IF OBJECT_ID(N'[dbo].[OutboxSubmissions]', N'U') IS NULL
BEGIN
    BEGIN TRY
    BEGIN TRANSACTION;
    CREATE TABLE [dbo].[OutboxSubmissions] (
        RecordKind TINYINT NOT NULL,
        ReceiptKey BINARY(32) NOT NULL,
        OutboxTable NVARCHAR(261) NOT NULL,
        MessageId NVARCHAR(255) NOT NULL,
        TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
        CanonicalVersion INT NOT NULL,
        SubmissionDigest BINARY(32) NOT NULL,
        AdmissionExpiresAt DATETIMEOFFSET(7) NOT NULL,
        PRIMARY KEY (RecordKind, ReceiptKey),
        CHECK (RecordKind IN (0,1) AND (RecordKind=1 OR ReceiptKey=CONVERT(BINARY(32),0x00)))
    );
    CREATE INDEX IX_OutboxSubmissions_Expiry ON [dbo].[OutboxSubmissions](RecordKind, AdmissionExpiresAt);
    INSERT INTO [dbo].[OutboxSubmissions]
        (RecordKind,ReceiptKey,OutboxTable,MessageId,TenantId,CanonicalVersion,SubmissionDigest,AdmissionExpiresAt)
        VALUES (0,CONVERT(BINARY(32),0x00),N'',N'',N'',0,CONVERT(BINARY(32),0x00),SYSUTCDATETIME());
    COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO
-- A table created before the tenant term pinned its collation compares TenantId under the SERVER
-- default, and the common SQL Server default is case-insensitive -- so 'Acme' = 'acme' and one
-- tenant's submissions match another's, silently. Every other tenant column in this script pins
-- Latin1_General_BIN2; this one was missed, so an existing estate needs it applied.
--
-- Guarded on the column's actual collation rather than on a version marker, so it is idempotent and
-- a table already pinned is left untouched.
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[dbo].[OutboxSubmissions]')
             AND name = N'TenantId'
             AND collation_name <> N'Latin1_General_BIN2')
BEGIN
    -- The index does not cover TenantId, so no index drop is required to alter the column.
    ALTER TABLE [dbo].[OutboxSubmissions]
        ALTER COLUMN TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL;
END
GO
-- An old receipt table or a missing floor has unknowable expiry history. Never
-- bootstrap from an empty receipt set: cleanup may already have erased evidence.
IF COL_LENGTH(N'[dbo].[OutboxSubmissions]', N'RecordKind') IS NULL
    THROW 51001, 'Prepared outbox protocol requires a fresh receipt estate or restoration of its complete expiry history.', 1;
GO
IF NOT EXISTS (SELECT 1 FROM [dbo].[OutboxSubmissions] WHERE RecordKind=0 AND ReceiptKey=CONVERT(BINARY(32),0x00))
    THROW 51002, 'Prepared outbox expiry control row is missing; restore durable history instead of reseeding.', 1;
GO

-- ---------------------------------------------------------------------------
-- Verification
-- ---------------------------------------------------------------------------
-- A run that reaches here has created or upgraded every object this script names. If one is absent, the
-- run did not do what it appeared to do, and the usual cause is a partial rename: some references were
-- changed and others were not, so the script has been building a table nobody reads. Failing here is the
-- difference between finding that now and finding it when the first drain returns nothing.
DECLARE @missing NVARCHAR(MAX) = N'';

IF OBJECT_ID(N'[dbo].[OutboxMessages]', N'U') IS NULL
    SET @missing = @missing + N' [dbo].[OutboxMessages]';
IF OBJECT_ID(N'[dbo].[OutboxFence]', N'U') IS NULL
    SET @missing = @missing + N' [dbo].[OutboxFence]';
IF OBJECT_ID(N'[dbo].[OutboxMessageTransports]', N'U') IS NULL
    SET @missing = @missing + N' [dbo].[OutboxMessageTransports]';
IF OBJECT_ID(N'[dbo].[DeadLetterQueue]', N'U') IS NULL
    SET @missing = @missing + N' [dbo].[DeadLetterQueue]';

IF OBJECT_ID(N'[dbo].[OutboxSubmissions]', N'U') IS NULL
    SET @missing = @missing + N' [dbo].[OutboxSubmissions]';

IF LEN(@missing) > 0
BEGIN
    RAISERROR(
        N'Excalibur outbox schema is incomplete -- these objects were not created:%s. If you renamed an object, replace EVERY occurrence of that name in this script; a partial rename creates an empty table under the default name and leaves the real one untouched.',
        16, 1, @missing);
END
GO
