-- Adds the certificate payload columns to a compliance schema provisioned before they existed.
--
-- WHY THIS SCRIPT IS NEEDED. Exceptions, UnreachedData, GeneratedAt and Version were added to the
-- CREATE TABLE in 001 rather than as an alteration. A new database therefore has them and an existing
-- one can never get them: 001 creates the table and does not alter it, so re-running 001 against an
-- already-provisioned schema does nothing. The schema verifier requires all four and refuses to start
-- without them, so the symptom is a startup refusal naming the missing column, with nothing to run.
-- This is that something. It is idempotent: each column is added only if absent, so applying it to a
-- schema that already has them is a no-operation.
--
-- WHY THE BACKFILL VALUES ARE SAFE, which is the part that needed deciding rather than typing. A
-- certificate's signature covers the canonical form of its payload, so inventing a value for an existing
-- row would normally risk making a genuine certificate verify as tampered. It does not here: a schema
-- missing these columns predates the current payload type entirely, so its rows were never signed over
-- today's canonical form and no backfill can contradict a signature that does not cover it.
--
--   Exceptions     '[]'         The payload's own default. An empty exception list is what a certificate
--                              with no exceptions carries, so this is the value the row would have had.
--   UnreachedData  NULL        Deliberately NULL rather than '[]'. The canonical form OMITS this
--                              property when it is absent; storing an empty array would restore a
--                              non-null empty list, the canonical form would then emit it, and the
--                              certificate would verify as a forgery on its way back out of the store.
--   GeneratedAt    CreatedAt   The nearest honest value available. It is also load-bearing rather than
--                              decorative: certificate queries order by it, so a null or a constant
--                              would collapse the ordering of every pre-existing row.
--   Version        '1.0'       NOT the current version. These rows predate the current payload shape,
--                              and labelling them with the current version would assert a structure
--                              they do not have -- a reader would then verify them under the current
--                              scheme and be told a genuine certificate was tampered with. A distinct
--                              earlier marker says what is true: this row was written by an earlier
--                              format and is not verifiable under the current one.

IF COL_LENGTH('compliance.ErasureCertificates', 'Exceptions') IS NULL
BEGIN
    ALTER TABLE [compliance].[ErasureCertificates] ADD [Exceptions] NVARCHAR(MAX) NULL;
END
GO

UPDATE [compliance].[ErasureCertificates] SET [Exceptions] = '[]' WHERE [Exceptions] IS NULL;
GO

IF COL_LENGTH('compliance.ErasureCertificates', 'UnreachedData') IS NULL
BEGIN
    -- Stays NULLABLE. See the note above: an empty array here produces a forgery verdict on read-back.
    ALTER TABLE [compliance].[ErasureCertificates] ADD [UnreachedData] NVARCHAR(MAX) NULL;
END
GO

IF COL_LENGTH('compliance.ErasureCertificates', 'GeneratedAt') IS NULL
BEGIN
    ALTER TABLE [compliance].[ErasureCertificates] ADD [GeneratedAt] DATETIMEOFFSET NULL;
END
GO

UPDATE [compliance].[ErasureCertificates] SET [GeneratedAt] = [CreatedAt] WHERE [GeneratedAt] IS NULL;
GO

IF COL_LENGTH('compliance.ErasureCertificates', 'Version') IS NULL
BEGIN
    ALTER TABLE [compliance].[ErasureCertificates] ADD [Version] NVARCHAR(16) NULL;
END
GO

UPDATE [compliance].[ErasureCertificates] SET [Version] = '1.0' WHERE [Version] IS NULL;
GO

-- The columns are tightened only AFTER the backfill, so the statements above cannot fail on an existing
-- row. Exceptions, GeneratedAt and Version are NOT NULL in a freshly created schema and must end up that
-- way here too, or the verifier's column check passes while the store's reads still meet a null.
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID('compliance.ErasureCertificates')
             AND name = 'Exceptions' AND is_nullable = 1)
BEGIN
    ALTER TABLE [compliance].[ErasureCertificates] ALTER COLUMN [Exceptions] NVARCHAR(MAX) NOT NULL;
END
GO

IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID('compliance.ErasureCertificates')
             AND name = 'GeneratedAt' AND is_nullable = 1)
BEGIN
    ALTER TABLE [compliance].[ErasureCertificates] ALTER COLUMN [GeneratedAt] DATETIMEOFFSET NOT NULL;
END
GO

IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID('compliance.ErasureCertificates')
             AND name = 'Version' AND is_nullable = 1)
BEGIN
    ALTER TABLE [compliance].[ErasureCertificates] ALTER COLUMN [Version] NVARCHAR(16) NOT NULL;
END
GO
