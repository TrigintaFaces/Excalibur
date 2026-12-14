-- Upgrade an existing DataProcessing task queue before deploying window-aware readers.
-- Rename the schema/table below if DataProcessingOptions uses non-default names.
-- Existing task identities, progress, attempts, and cursors are preserved.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH(N'DataProcessor.DataTaskRequests', N'BackfillOperationId') IS NULL
    ALTER TABLE [DataProcessor].[DataTaskRequests] ADD [BackfillOperationId] UNIQUEIDENTIFIER NULL;
IF COL_LENGTH(N'DataProcessor.DataTaskRequests', N'BackfillCutoffUtc') IS NULL
    ALTER TABLE [DataProcessor].[DataTaskRequests] ADD [BackfillCutoffUtc] DATETIMEOFFSET NULL;
IF COL_LENGTH(N'DataProcessor.DataTaskRequests', N'BackfillFromUtc') IS NULL
    ALTER TABLE [DataProcessor].[DataTaskRequests] ADD [BackfillFromUtc] DATETIMEOFFSET NULL;

-- Dynamic compilation permits adding the constraint in the same batch as the new columns.
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id=OBJECT_ID(N'DataProcessor.DataTaskRequests')
      AND name=N'CK_DataTaskRequests_BackfillWindow')
    EXEC(N'ALTER TABLE [DataProcessor].[DataTaskRequests] WITH CHECK
        ADD CONSTRAINT [CK_DataTaskRequests_BackfillWindow] CHECK
        ((BackfillOperationId IS NULL AND BackfillCutoffUtc IS NULL AND BackfillFromUtc IS NULL)
         OR (BackfillOperationId IS NOT NULL AND BackfillCutoffUtc IS NOT NULL
             AND BackfillOperationId <> ''00000000-0000-0000-0000-000000000000''
             AND (BackfillFromUtc IS NULL OR BackfillFromUtc < BackfillCutoffUtc)));');

COMMIT TRANSACTION;
