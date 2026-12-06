-- SQL Server requires SET QUOTED_IDENTIFIER ON to create an index or constraint over a
-- COMPUTED column, and sqlcmd defaults it OFF. Without the setting below this script fails
-- with Msg 1934 and creates NOTHING -- a runner that does not check exit status gets a
-- database with no instance index at all. Measured on SQL Server 2022: exit 1 and zero
-- tables without it, exit 0 with it.
-- No GO after these: GO is a client batch separator, not T-SQL, and this script is also
-- executed as a SINGLE command by callers that do not split batches. The setting applies
-- within its own batch and persists across later ones, so it is not needed.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

-- SQL Server Schema for Excalibur.Workflows.SqlServer
-- Version: 1.0
--
-- Creates the table required by the durable workflow instance index: which workflow instances are
-- unfinished, when each is next due, and which worker holds the lease on it. The store never creates
-- this table at runtime: run this script against the target database before the first workflow starts.
--
-- Table and schema names are configurable. This script uses the defaults:
--
--     SqlServerWorkflowInstanceIndexOptions.SchemaName = "dbo"
--     SqlServerWorkflowInstanceIndexOptions.TableName  = "workflow_instance_index"
--
-- If you override either of those, rename the corresponding object below to match.
--
-- The PRIMARY KEY (TenantId, TenantIdLength, InstanceId) is load-bearing: it is what makes creating
-- an instance an insert that a second creator cannot repeat, so a second StartAsync for the same
-- instance can never reset the fencing token. Every claim, renewal, release and wake is a conditional
-- UPDATE that compares against the server's own clock (SYSDATETIMEOFFSET()), never a client clock.
--
-- The script is idempotent and also migrates: re-running it against a table an earlier version created adds
-- what that table lacks (the visibility columns and the listing index) and changes nothing else. Rows that
-- predate the migration report the migration instant as their creation time and no recorded outcome.

IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[workflow_instance_index]') AND type = N'U')
BEGIN
    CREATE TABLE [dbo].[workflow_instance_index] (
        -- A component of the instance's identity, never a filter over it, and never defaulted: the same
        -- instance id under two tenants is two instances. BIN2 so 'Acme' and 'acme' are two tenants.
        TenantId        NVARCHAR(64)  COLLATE Latin1_General_BIN2 NOT NULL,

        -- BIN2 equality still pads trailing spaces; the length keeps ordinal identities distinct.
        TenantIdLength  AS DATALENGTH(TenantId) PERSISTED NOT NULL,

        InstanceId      NVARCHAR(200) COLLATE Latin1_General_BIN2 NOT NULL,
        WorkflowName    NVARCHAR(200) NOT NULL,

        -- 0 = Active, 1 = Terminal, 2 = Suspended. Only an active entry is ever claimed.
        Status          TINYINT       NOT NULL,

        -- When the instance is next due, by the server's clock. NULL = only a wake makes it due.
        NextWakeAt      DATETIMEOFFSET(7) NULL,

        Owner           NVARCHAR(200) COLLATE Latin1_General_BIN2 NULL,
        LeaseUntil      DATETIMEOFFSET(7) NULL,

        -- Incremented by every claim; renew and release succeed only for the (Owner, FencingToken) holding it.
        FencingToken    BIGINT        NOT NULL,

        -- Incremented by every wake. A release writes the caller's wake time only when it is unchanged
        -- since the claim, so a signal admitted during an episode is never lost to that episode's release.
        WakeSeq         BIGINT        NOT NULL,

        -- Visibility (IWorkflowStoreAdmin): when the entry was created and ended, by the server's clock,
        -- and how it ended (a WorkflowStatus value), recorded with the terminal release.
        CreatedAt       DATETIMEOFFSET(7) NOT NULL,
        EndedAt         DATETIMEOFFSET(7) NULL,
        Outcome         TINYINT       NULL,

        CONSTRAINT PK_workflow_instance_index PRIMARY KEY (TenantId, TenantIdLength, InstanceId)
    );

    -- The pump's claim: active, due, earliest first.
    CREATE INDEX IX_workflow_instance_index_due
        ON [dbo].[workflow_instance_index] (Status, NextWakeAt)
        INCLUDE (Owner, LeaseUntil);

END
GO

-- Migration from a table created by an earlier version of this script.
IF COL_LENGTH(N'[dbo].[workflow_instance_index]', N'CreatedAt') IS NULL
    ALTER TABLE [dbo].[workflow_instance_index] ADD CreatedAt DATETIMEOFFSET(7) NOT NULL
        CONSTRAINT DF_workflow_instance_index_CreatedAt DEFAULT SYSDATETIMEOFFSET();
IF COL_LENGTH(N'[dbo].[workflow_instance_index]', N'EndedAt') IS NULL
    ALTER TABLE [dbo].[workflow_instance_index] ADD EndedAt DATETIMEOFFSET(7) NULL;
IF COL_LENGTH(N'[dbo].[workflow_instance_index]', N'Outcome') IS NULL
    ALTER TABLE [dbo].[workflow_instance_index] ADD Outcome TINYINT NULL;
GO

-- The admin listing: one tenant's instances, newest first.
IF NOT EXISTS (SELECT * FROM sys.indexes
               WHERE name = N'IX_workflow_instance_index_listing' AND object_id = OBJECT_ID(N'[dbo].[workflow_instance_index]'))
    CREATE INDEX IX_workflow_instance_index_listing
        ON [dbo].[workflow_instance_index] (TenantId, CreatedAt DESC)
        INCLUDE (WorkflowName, Status, Outcome, EndedAt);
GO
