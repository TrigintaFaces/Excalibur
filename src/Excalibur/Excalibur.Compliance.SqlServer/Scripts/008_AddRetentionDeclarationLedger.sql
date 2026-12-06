-- SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
-- SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
--
-- SQL Server requires SET QUOTED_IDENTIFIER ON to create an index or constraint over a
-- COMPUTED column, and sqlcmd defaults it OFF. Without the setting below this script fails
-- with Msg 1934 and creates NOTHING -- a runner that does not check exit status gets a
-- database with no ledger at all. Measured on SQL Server 2022: exit 1 and zero tables
-- without it, exit 0 with it.
-- No GO after these: GO is a client batch separator, not T-SQL, and this script is also
-- executed as a SINGLE command by callers that do not split batches. The setting applies
-- within its own batch and persists across later ones, so it is not needed.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
--
-- Records which aggregate-retention declarations some process in this deployment has witnessed.
--
-- WHY THIS TABLE EXISTS. A retention declaration -- the statement that an aggregate type must survive an
-- erasure because the law requires the record kept -- lives in the APPLICATION'S CODE. Each instance
-- builds its own set in its own constructor and nothing compares one instance's set against another's.
-- So during a rolling deploy that ADDS a declaration, an instance running the previous version holds a
-- smaller set, and by its own view it is erasing a type with no retention: it irreversibly destroys the
-- key, the escrow and the recovery tokens for data the deploy declares retained, and certifies the
-- erasure Completed. Nothing raises and nothing is logged, because by that instance's view it was right.
--
-- This table is the deployment-wide record that lets an instance discover it is behind and withhold the
-- irreversible act. Everything else in this schema that governs destruction is already durable -- the
-- requests, the legal holds, the key ledgers, the token fingerprint. The declaration was the only input
-- to an irreversible act that existed solely as a local snapshot.
--
-- Every statement is guarded, so the script is safe to re-run and safe to apply to a database that
-- already has part of it.

-- ---------------------------------------------------------------------------------------------------
-- ONE ROW PER DECLARED (tenant, aggregate type) PAIR.
--
-- NOT ONE SET-VALUED ROW, and the difference is a lost update. A single row holding the whole set makes
-- recording a read-modify-write: two instances starting together each read the set, each write their own
-- union, and the first one's additions are gone -- which is exactly the state this table exists to
-- detect, manufactured by the table itself. Per-pair rows make the union form BY CONSTRUCTION: for each
-- pair exactly one insert wins and every other is a no-op, with no read in the write path at all.
--
-- Exact tenant/type identity is enforced by the natural unique NONCLUSTERED key, including both
-- byte lengths because binary-collated SQL text equality still pads trailing spaces. Its maximum
-- width is 1160 bytes, below the 1700-byte nonclustered-index limit. The clustered primary key uses
-- a narrow surrogate so the advertised tenant/type maxima do not exceed its 900-byte limit.
--
-- THERE IS NO WRITE-ONCE TRIGGER, and that is the difference from the token-fingerprint table rather
-- than an omission. A fingerprint must NEVER change, so write-once is its invariant. A declaration set
-- legitimately GROWS -- adding retentions over time is the supported workflow -- and a withdrawal must
-- be able to tombstone a row IN PLACE. The tombstone occupies the key, which is what stops a later
-- instance whose code still declares a withdrawn retention from resurrecting it.
--
-- BOTH KEY COLUMNS CARRY AN EXPLICIT BINARY COLLATION. The framework compares both ordinally. On a
-- database whose default collation folds case, two distinct aggregate types would collapse onto one row
-- and the staleness comparison would report a declaration as recorded when the deployment had recorded
-- a different one -- a passing check over a false premise.
-- ---------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'[compliance].[ErasureRetentionDeclarations]') IS NULL
BEGIN
    CREATE TABLE [compliance].[ErasureRetentionDeclarations] (
        [DeclarationId] BIGINT IDENTITY(1,1) NOT NULL,
        [TenantId] NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
        [AggregateType] NVARCHAR(512) COLLATE Latin1_General_BIN2 NOT NULL,
        [TenantIdLength] AS DATALENGTH([TenantId]) PERSISTED NOT NULL,
        [AggregateTypeLength] AS DATALENGTH([AggregateType]) PERSISTED NOT NULL,
        [RecordedAt] DATETIMEOFFSET NOT NULL
            CONSTRAINT [DF_ErasureRetentionDeclarations_RecordedAt] DEFAULT SYSDATETIMEOFFSET(),

        -- A WITHDRAWAL TOMBSTONES RATHER THAN DELETES, so "this deployment withdrew the obligation" and
        -- "this deployment never recorded it" stay distinguishable to an auditor and to the comparison.
        -- All three withdrawal columns move together: a tombstone with no actor and no reason records
        -- that an obligation ended and nothing about the ground for ending it, which is the half an
        -- auditor asks for.
        [WithdrawnAt] DATETIMEOFFSET NULL,
        [WithdrawnBy] NVARCHAR(256) NULL,
        [WithdrawalReason] NVARCHAR(1000) NULL,

        CONSTRAINT [PK_ErasureRetentionDeclarations]
            PRIMARY KEY CLUSTERED ([DeclarationId]),
        CONSTRAINT [UQ_ErasureRetentionDeclarations_Identity] UNIQUE NONCLUSTERED
            ([TenantId], [TenantIdLength], [AggregateType], [AggregateTypeLength]),
        CONSTRAINT [CK_ErasureRetentionDeclarations_TypeNotBlank]
            CHECK (LEN(LTRIM(RTRIM([AggregateType]))) > 0),
        CONSTRAINT [CK_ErasureRetentionDeclarations_WithdrawalComplete]
            CHECK (([WithdrawnAt] IS NULL AND [WithdrawnBy] IS NULL AND [WithdrawalReason] IS NULL)
                OR ([WithdrawnAt] IS NOT NULL AND [WithdrawnBy] IS NOT NULL
                    AND [WithdrawalReason] IS NOT NULL))
    );
END;
GO

-- ---------------------------------------------------------------------------------------------------
-- The read on the erasure path asks for one tenant's declarations, which the tenant's leading position
-- in the clustered key already serves. This index is declared anyway because the framework's schema
-- verifier asks which columns a read locates rows by: a database whose key was provisioned in the other
-- order would otherwise pass verification while every read scanned the table.
-- ---------------------------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ErasureRetentionDeclarations_Tenant')
BEGIN
    CREATE INDEX [IX_ErasureRetentionDeclarations_Tenant]
        ON [compliance].[ErasureRetentionDeclarations] ([TenantId]);
END;
GO
