-- SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
-- SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
--
-- Moves CUSTODY of an erasure execution out of the status column and into columns of its own.
--
-- WHY THESE COLUMNS EXIST. Claiming an erasure for execution is already a genuine atomic claim: one
-- conditional UPDATE that moves the row from scheduled to in-progress with the expected state inside its
-- own WHERE clause, so exactly one caller of N wins. What the claim does NOT carry is any record of WHO
-- holds it or FOR HOW LONG, and that absence has two consequences.
--
-- First, an execution interrupted by a host shutdown stays in-progress forever. Every query that looks
-- for work to do correctly excludes an in-progress row -- it is, as far as the schema can say, being
-- worked on -- so the request is never offered to anybody again. Nothing throws and nothing is logged.
-- The subject's data is not erased, the request is not failed, and no operator has a row to look at.
--
-- Second, and the reason this is not merely a liveness problem: the status column is being asked to
-- carry two independent facts at once. OUTCOME is what happened to the erasure. CUSTODY is whether some
-- process is currently responsible for it. Encoding custody in the outcome axis is why there is no way
-- to say "nobody is working on this and nothing has happened to it yet" about a row that was once
-- claimed. These two columns give custody its own axis and leave the outcome axis alone -- deliberately
-- adding NO new status value, because a new status would put custody back where the defect is.
--
-- THE IDENTITY IS OPAQUE AND IS NOT A SEQUENCE. It exists to answer one question -- "is this write
-- coming from the claim that is currently held?" -- by equality and nothing else. It is NOT a fencing
-- token: a fencing token orders successive tenures against a resource shared by many rows, such as a
-- leader writing a shared log, and the resource fenced here is ONE REQUEST ROW and the attestation it
-- carries on that row -- its status, its completion, its certificate reference. Ordering is decided by
-- the store, because a claim is a single conditional UPDATE and the store picks which of two contenders
-- wins. The moment anything compares two identities for order, the tenure half has been reinvented, and
-- reinvented badly: there would be a counter to persist, to hand out monotonically, and to exhaust,
-- buying nothing this equality check does not already give.
--
-- THE DESTRUCTION LEDGER AND THE STAGED INTENTS ARE WRITTEN INSIDE THE FENCE, and they were not when this
-- script first shipped. Each write presents the claim identity and is applied only while the request still
-- carries it, in the same statement. The rows themselves stay shared across claims: a later claim on the
-- request, and any other request of the same data subject, reads a staged intent and records the
-- destruction from it. That sharing is how a retried erasure attests what an earlier pass achieved.
--
-- WHY A REFUSED LEDGER WRITE LOSES NOTHING. The generation is staged BEFORE the key is destroyed, and a
-- refused write leaves the staged row in place. So a superseded writer's generation is on file for the
-- holder of the request, which records it once the key provider confirms the material is gone.
--
-- Superseded wording, quoted so a reader who acted on it recognises it: "THE DESTRUCTION LEDGER AND THE
-- STAGED INTENTS ARE DELIBERATELY OUTSIDE THE FENCE ... Refusing a ledger write because the writer's claim
-- was superseded destroys the only evidence that the material is gone." That was true while the
-- generation was read after the destruction. Left unfenced, a superseded executor recorded, went on to
-- its next key, and destroyed that too.
--
-- A LAPSE DOES NOT REVOKE; A RE-CLAIM REVOKES. The expiry term belongs in the CLAIM's own predicate and
-- in the queries that discover work, and NOWHERE ELSE -- in particular never in a fenced write. The
-- index below makes "AND claim_expires_at > now()" look like a natural addition to the completion and
-- status statements, and adding it there is the opposite of safe: an executor whose run outlasted its
-- lease but whom nobody superseded would be refused its own completion, leaving the keys destroyed, the
-- erasure performed, and no certificate ever issued. A fenced write compares the identity and only the
-- identity. A superseded holder learns it lost the request when its first fenced write is refused. The
-- staged intent is such a write and comes BEFORE each key's destruction, so the holder is stopped before
-- the key provider is called; a claim lost after a key was staged still lets that one destruction through.
--
-- IMPLEMENTATIONS MUST NOT TRUNCATE A PRESENTED IDENTITY BEFORE COMPARING IT. The column is 64
-- characters wide; a parameter typed to that width would silently make a 65-character presented value
-- match a 64-character stored one. Only the store mints an identity, so the insert side cannot produce
-- an over-long value; the compare side is where a bound parameter would cut one.
--
-- THE EXPIRY IS WRITTEN AND COMPARED BY THE SERVER, NEVER BY THE CLAIMING PROCESS. It defaults from
-- now() at the database and every lapse test compares against now() at the database. A process-side
-- instant passed in as a parameter would make the lapse a comparison between two machines' clocks, which
-- is the one comparison that may never decide anything: a claimant whose clock runs fast would hand
-- itself a lease that has already expired, and one whose clock runs slow would hold a lease nobody else
-- can take. The existing code passes a process-side instant into the status CAS, which is harmless for a
-- grace period and is not harmless for a lease.
--
-- Every statement is guarded, so the script is safe to re-run and safe to apply to a database that
-- already has part of it.

-- ---------------------------------------------------------------------------------------------------
-- THE TWO CUSTODY COLUMNS.
--
-- Both NULLABLE, and null is the normal resting state: a scheduled request that nobody has claimed, and
-- a request whose work is finished, both hold null in both columns. That is why there is no default
-- here. A default would have to assert either that every existing row is claimed or that every existing
-- row's claim expired at some instant nobody measured, and both are fabrications about rows that were
-- written before custody was a thing this schema tracked. An unclaimed row is the honest reading of
-- every row that exists today, and it is also the correct one: no process is holding any of them.
--
-- They are added to the REQUESTS table rather than to a table of their own because custody is a property
-- of the request, it is read on the same statement that reads the status, and it is written by the same
-- single UPDATE that grants the claim. A separate table would make the claim two writes, and two writes
-- are not an atomic claim.
ALTER TABLE "compliance"."erasure_requests"
    ADD COLUMN IF NOT EXISTS claim_identity VARCHAR(64) COLLATE "C" NULL;

ALTER TABLE "compliance"."erasure_requests"
    ADD COLUMN IF NOT EXISTS claim_expires_at TIMESTAMPTZ NULL;

-- ---------------------------------------------------------------------------------------------------
-- THE TWO COLUMNS ARE ALL-NULL OR ALL-NON-NULL, ENFORCED BY THE DATABASE.
--
-- An identity with no expiry is a claim that can never lapse, which is the defect this migration exists
-- to remove, reintroduced one column at a time. An expiry with no identity is a lapse test that no write
-- can ever be fenced against. Neither half is meaningful alone, so neither half may exist alone, and
-- stating that as a constraint rather than as a convention is what makes a provider that writes only one
-- of them fail loudly instead of silently producing an unfenceable row.
--
-- This is the same shape as the ownership column group elsewhere in this product, and it is stated here
-- rather than inherited, because a check constraint is the only thing that holds when a future statement
-- is written by somebody who has not read this comment.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_erasure_requests_claim_pairing'
          AND conrelid = '"compliance"."erasure_requests"'::regclass
    ) THEN
        ALTER TABLE "compliance"."erasure_requests"
            ADD CONSTRAINT ck_erasure_requests_claim_pairing
            CHECK (
                (claim_identity IS NULL AND claim_expires_at IS NULL)
                OR (claim_identity IS NOT NULL AND claim_expires_at IS NOT NULL)
            );
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------
-- A PARTIAL INDEX FOR THE LAPSE PREDICATE, AND ONLY FOR IT.
--
-- TWO queries that find work to do gain a lapse term, not one: the scheduled-request query becomes
-- "scheduled, OR claimed with an expiry now in the past", and the awaiting-key-destruction query needs
-- the same term once the confirmation pass takes a claim of its own -- without it two confirmers run
-- concurrently and the second is refused at its first write on every poll, forever. This index serves
-- both. The
-- second disjunct is the new one and it is selective: at any instant almost no claim has lapsed, and the
-- rows that matter are exactly those with a non-null expiry. A partial index covers that disjunct
-- without carrying the overwhelming majority of rows, which hold null here and are found through the
-- existing status index instead.
--
-- Indexed on the expiry ALONE rather than on (status, expiry): the pairing constraint above already
-- means a non-null expiry implies a held claim, so the status term adds no selectivity that the WHERE
-- clause of the index has not already applied.
CREATE INDEX IF NOT EXISTS ix_erasure_requests_claim_expires_at
    ON "compliance"."erasure_requests" (claim_expires_at)
    WHERE claim_expires_at IS NOT NULL;
