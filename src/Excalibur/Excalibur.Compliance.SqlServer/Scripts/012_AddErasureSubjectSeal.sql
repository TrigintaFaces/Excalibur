-- SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
-- SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
--
-- Adds the erasure subject seal: one table, and one column on the mint ledger.
--
-- WHY THE TABLE EXISTS. An erasure enumerates a data subject's key handles, destroys the keys and
-- records its completion. A write for the same subject could provision a key between the enumeration
-- and the completion, and the completion was then recorded over live key material. The erasure now
-- seals the subject while it enumerates and destroys, and this table is where the seal lives.
--
-- WHAT IT HOLDS. One row per owner and data subject an erasure has ever sealed.
--   Epoch            raised by one every time a seal is taken, and never otherwise. A writer reads it
--                    in the statement that records its mint intent and presents it when it confirms
--                    the mint, so a seal that came and went in between is seen.
--   SealedBy         the claim of the erasure holding the seal; NULL while the subject is unsealed.
--   SealedByRequest  the erasure request that claim belongs to, so a refused writer can be told which
--                    request to look at.
--   SealExpiresAt    the instant the holder's claim lapses. A lapse does NOT release the seal: it lets
--                    another erasure take it. It is compared with SYSUTCDATETIME() at the server.
-- A subject with no row is unsealed at epoch zero, so no row is needed to provision a key.
--
-- WHY THE COLUMN EXISTS. ErasureMintedKeys.AbandonedAt records that a mint intent will not be
-- completed: its writer was refused when it confirmed, or the erasure holding the seal abandoned it
-- because the writer never finished. Without it an intent whose writer died stayed pending for ever
-- and no erasure of that data subject could complete. A row with MintedAt and AbandonedAt both NULL is
-- a write in flight.
--
-- NULLABLE, with no default and no backfill: every row written before this column existed is either
-- confirmed or a write in flight, and NULL is the true reading of both.
--
-- Guarded, so the script is safe to re-run.

IF NOT EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'[compliance].[ErasureMintedKeys]') AND name = N'AbandonedAt')
BEGIN
    ALTER TABLE [compliance].[ErasureMintedKeys]
        ADD AbandonedAt DATETIMEOFFSET NULL;
END
GO

IF OBJECT_ID(N'[compliance].[ErasureSubjectSeals]', N'U') IS NULL
BEGIN
    CREATE TABLE [compliance].[ErasureSubjectSeals] (
        TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
        DataSubjectIdHash NVARCHAR(128) COLLATE Latin1_General_BIN2 NOT NULL,
        Epoch BIGINT NOT NULL,
        SealedBy NVARCHAR(64) COLLATE Latin1_General_BIN2 NULL,
        SealedByRequest UNIQUEIDENTIFIER NULL,
        SealExpiresAt DATETIMEOFFSET NULL,
        CONSTRAINT PK_ErasureSubjectSeals PRIMARY KEY (TenantId, DataSubjectIdHash)
    );
END
GO

-- A status write clears the seal its request holds, and finds it by the request.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'IX_ErasureSubjectSeals_Request'
                 AND object_id = OBJECT_ID(N'[compliance].[ErasureSubjectSeals]'))
BEGIN
    CREATE INDEX IX_ErasureSubjectSeals_Request ON [compliance].[ErasureSubjectSeals] (SealedByRequest);
END
GO
