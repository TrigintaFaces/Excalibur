-- Durable initialization for shared SQL Server CDC / missing-only backfill.
-- Run in the CDC state database before initializing an operation. This is NOT a delivery checkpoint.
CREATE TABLE dbo.CdcBackfillCutovers
(
    OperationId uniqueidentifier NOT NULL CONSTRAINT PK_CdcBackfillCutovers PRIMARY KEY,
    CutoffUtc datetimeoffset(7) NOT NULL,
    FromUtc datetimeoffset(7) NULL,
    DatabaseConnectionIdentifier nvarchar(256) NOT NULL,
    DatabaseName nvarchar(256) NOT NULL,
    CaptureInstances nvarchar(max) NOT NULL,
    SourceTimeZoneId nvarchar(256) NOT NULL,
    InitialPosition binary(10) NOT NULL,
    CONSTRAINT CK_CdcBackfillCutovers_Window CHECK (FromUtc IS NULL OR FromUtc < CutoffUtc)
);
