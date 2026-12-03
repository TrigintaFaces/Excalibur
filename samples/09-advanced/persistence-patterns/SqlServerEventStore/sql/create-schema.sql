-- SQLCMD driver for the canonical SQL Server event-sourcing schema.
-- Run sqlcmd with its working directory set to the canonical provider Scripts directory.
-- Requires a fresh schema: CREATE statements are not rerunnable and do not upgrade existing objects.
:On Error exit
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
GO

:r "001_CreateEventStoreSchema.sql"
:r "002_CreateSnapshotSchema.sql"
:r "003_CreateCursorMapSchema.sql"
:r "004_CreateSubscriptionCheckpointSchema.sql"
-- 005 is a per-projection template, not a provisioning script.
-- SQL projections require SqlServerProjectionSchema.CreateTableScript(configuredTableName).
:r "006_CreateOperationReceipts.sql"
