-- SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
-- SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
--
-- Adds the wrapped data key to both key-escrow tables.
--
-- WHY THESE COLUMNS EXIST. A key service that only WRAPS -- which is what a cloud KMS or an HSM offers,
-- because the non-export property is the reason to use one -- holds no key material a reader can ask for
-- a second time. The escrow path encrypts with a locally generated data key and asks the key service to
-- wrap it, so after the write the data key exists in exactly one place. Until these columns that place did
-- not exist: the escrow row recorded the master key's handle and version, which names a key such a service
-- cannot hand back. The escrow write succeeded and returned a receipt, and the recovery it exists for could
-- not run. That ordering is what makes it worth an upgrade script rather than a note: the write was the
-- only moment the operator could still have acted, and it was silent.
--
-- WHY BOTH TABLES. The path encrypts through the master key service TWICE. KeyEscrow holds the escrowed
-- key, read back when a custodian batch is wrapped. KeyEscrowWrap holds the outer layer of that batch
-- wrap, read back at recovery. The second is unreachable until the first works, so adding the columns to
-- only one table leaves recovery broken while appearing to fix the path.
--
-- WHY ALL THREE PER TABLE. The identity is not decoration: an unwrap resolves the key version that
-- performed the wrap rather than whichever version is current at read time, so a row carrying the blob and
-- losing the identity unwraps against the wrong version once the master key has rotated. The algorithm is
-- recorded for the same reason -- the provider names it, and a reader must not guess.
--
-- NULLABLE, with no default and no backfill. The null is load-bearing rather than permissive: a key
-- service that EXPORTS material wraps nothing, so a null blob is what selects the exported-material read
-- path. Which of the two schemes produced a row is therefore decided by the row rather than by how the
-- reader happens to be configured, and a row stays readable after that configuration changes.
--
-- NO BACKFILL IS POSSIBLE, AND NONE IS OWED. A row written before these columns existed under a key
-- service that exports material is correct as it stands and keeps working: null is its true reading. A row
-- written under a wrapping-only key service cannot be repaired by anything, because repairing it would
-- require reading it, which is the operation that does not work. Such a row must be re-escrowed from the
-- key it was taken from, if that key is still held; recover nothing from the row itself.
--
-- WHY A SEPARATE SCRIPT RATHER THAN AN EDIT TO 002. Every statement in 002 is guarded on the TABLE
-- existing, so re-running it against a database provisioned earlier adds no columns and reports success.
-- A database that has already run 002 therefore needs this script; a fresh one gets the columns from 002
-- and this becomes a no-op.
--
-- EVERY GUARD TESTS THE TABLE AS WELL AS THE COLUMN, AND THAT IS NOT BELT-AND-BRACES. 002 is the one
-- OPTIONAL script in this set -- a consumer who never registers key escrow never runs it, so these two
-- tables legitimately do not exist. OBJECT_ID returns NULL for an absent table, a NULL object_id matches
-- no row in sys.columns, and a column guard alone would therefore read "the column is missing" and run an
-- ALTER against a table that is not there. The whole script would fail on a database that is entirely
-- correct, which is the opposite of what a guarded migration is for.

IF OBJECT_ID(N'[compliance].[KeyEscrow]', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrow]') AND name = N'WrappedKeyBlob')
BEGIN
    ALTER TABLE [compliance].[KeyEscrow]
        ADD WrappedKeyBlob VARBINARY(MAX) NULL;
END
GO

IF OBJECT_ID(N'[compliance].[KeyEscrow]', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrow]') AND name = N'WrappingKeyId')
BEGIN
    ALTER TABLE [compliance].[KeyEscrow]
        ADD WrappingKeyId NVARCHAR(256) NULL;
END
GO

IF OBJECT_ID(N'[compliance].[KeyEscrow]', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrow]') AND name = N'WrappingAlgorithm')
BEGIN
    ALTER TABLE [compliance].[KeyEscrow]
        ADD WrappingAlgorithm NVARCHAR(128) NULL;
END
GO

IF OBJECT_ID(N'[compliance].[KeyEscrowWrap]', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrowWrap]') AND name = N'OuterWrappedKeyBlob')
BEGIN
    ALTER TABLE [compliance].[KeyEscrowWrap]
        ADD OuterWrappedKeyBlob VARBINARY(MAX) NULL;
END
GO

IF OBJECT_ID(N'[compliance].[KeyEscrowWrap]', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrowWrap]') AND name = N'OuterWrappingKeyId')
BEGIN
    ALTER TABLE [compliance].[KeyEscrowWrap]
        ADD OuterWrappingKeyId NVARCHAR(256) NULL;
END
GO

IF OBJECT_ID(N'[compliance].[KeyEscrowWrap]', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrowWrap]') AND name = N'OuterWrappingAlgorithm')
BEGIN
    ALTER TABLE [compliance].[KeyEscrowWrap]
        ADD OuterWrappingAlgorithm NVARCHAR(128) NULL;
END
GO
