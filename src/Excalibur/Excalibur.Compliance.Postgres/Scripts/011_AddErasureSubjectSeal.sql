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
--   epoch              raised by one every time a seal is taken, and never otherwise. A writer reads
--                      it in the statement that records its mint intent and presents it when it
--                      confirms the mint, so a seal that came and went in between is seen.
--   sealed_by          the claim of the erasure holding the seal; NULL while the subject is unsealed.
--   sealed_by_request  the erasure request that claim belongs to, so a refused writer can be told
--                      which request to look at.
--   seal_expires_at    the instant the holder's claim lapses. A lapse does NOT release the seal: it
--                      lets another erasure take it. It is compared with now() at the server.
-- A subject with no row is unsealed at epoch zero, so no row is needed to provision a key.
--
-- WHY THE COLUMN EXISTS. erasure_minted_keys.abandoned_at records that a mint intent will not be
-- completed: its writer was refused when it confirmed, or the erasure holding the seal abandoned it
-- because the writer never finished. Without it an intent whose writer died stayed pending for ever
-- and no erasure of that data subject could complete. A row with minted_at and abandoned_at both NULL
-- is a write in flight.
--
-- NULLABLE, with no default and no backfill: every row written before this column existed is either
-- confirmed or a write in flight, and NULL is the true reading of both.
--
-- Guarded, so the script is safe to re-run.

ALTER TABLE "compliance"."erasure_minted_keys"
    ADD COLUMN IF NOT EXISTS abandoned_at TIMESTAMPTZ NULL;

CREATE TABLE IF NOT EXISTS "compliance"."erasure_subject_seals" (
    tenant_id TEXT COLLATE "C" NOT NULL,
    data_subject_id_hash TEXT COLLATE "C" NOT NULL,
    epoch BIGINT NOT NULL,
    sealed_by TEXT COLLATE "C" NULL,
    sealed_by_request UUID NULL,
    seal_expires_at TIMESTAMPTZ NULL,
    PRIMARY KEY (tenant_id, data_subject_id_hash)
);

-- A status write clears the seal its request holds, and finds it by the request.
CREATE INDEX IF NOT EXISTS ix_erasure_subject_seals_request
    ON "compliance"."erasure_subject_seals" (sealed_by_request);
