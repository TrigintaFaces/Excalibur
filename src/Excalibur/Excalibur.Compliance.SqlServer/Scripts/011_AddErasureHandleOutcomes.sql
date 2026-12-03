-- SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
-- SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
--
-- Adds the per-handle outcome record to an erasure request.
--
-- WHY THIS COLUMN EXISTS. An erasure enumerates the key handles of a data subject and acts on each one.
-- Until this column, the only thing it recorded per handle was a destruction: a handle it looked at and
-- could do nothing about left no trace, so a request could be reported complete over it. The commonest
-- way to get there needs no concurrency at all. A key that is already deleted-but-recoverable when the
-- erasure reaches it is invisible to the key lookup, so no generation is read and nothing is staged; the
-- provider then schedules it, and once it is purged there is nothing a destruction record could be
-- written under. Another handle's record carried the request to completion, and every read of data
-- encrypted under the first handle failed from then on.
--
-- WHAT IT HOLDS. A JSON array, one entry appended for each outcome the erasure establishes about a
-- handle: destroyed, absent (nothing was there), awaiting the provider's destruction, or cannot be
-- confirmed, with the reason. The latest entry for a handle is the one that stands. An erasure completes
-- only when every handle it enumerated ends in destroyed or absent.
--
-- WHY IT IS ON THE REQUEST ROW AND NOT IN A TABLE OF ITS OWN. It is the request's own record, it is read
-- with the request, and every write to it is conditional on the request still carrying the writer's
-- claim. On this row that condition is a term of the same UPDATE that appends the entry, so a run another
-- instance has taken over cannot settle a handle. In a second table it would be a second statement.
--
-- WHY APPEND AND NOT REPLACE. Appending needs no read first. A statement that read the array, changed one
-- entry and wrote it back would have a window between the read and the write in which another writer's
-- entry is lost.
--
-- NULLABLE, with no default and no backfill: a request that has enumerated nothing has no outcomes, and
-- that is the true reading of every row written before this column existed. A request that was already
-- awaiting its provider's destruction when this is applied carries no outcomes and is not completed by
-- the confirmation pass, which says so on the request.
--
-- Guarded, so the script is safe to re-run. Requires SQL Server 2016 or later for the JSON functions the
-- store appends with.

IF NOT EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'[compliance].[ErasureRequests]') AND name = N'HandleOutcomes')
BEGIN
    ALTER TABLE [compliance].[ErasureRequests]
        ADD HandleOutcomes NVARCHAR(MAX) NULL;
END
GO
