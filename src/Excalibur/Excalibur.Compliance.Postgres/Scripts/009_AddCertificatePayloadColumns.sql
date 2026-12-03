-- Adds the certificate payload columns to a compliance schema provisioned before they existed.
--
-- WHY THIS SCRIPT IS NEEDED. exceptions, generated_at and version were added to the CREATE TABLE in 001
-- rather than as an alteration. A new database therefore has them and an existing one can never get
-- them: 001 is CREATE TABLE IF NOT EXISTS, so re-running it against an already-provisioned schema does
-- nothing at all. The schema verifier requires these columns and refuses to start without them, so the
-- symptom is a startup refusal naming the missing column, with nothing a consumer can run. This is that
-- something, and it is idempotent -- ADD COLUMN IF NOT EXISTS, so applying it twice is a no-operation.
--
-- WHY THE BACKFILL VALUES ARE SAFE, which is the part that needed deciding rather than typing. A
-- certificate's signature covers the canonical form of its payload, so inventing a value for an existing
-- row would normally risk making a genuine certificate verify as tampered. It does not here: a schema
-- missing these columns predates the current payload type entirely, so its rows were never signed over
-- today's canonical form, and no backfill can contradict a signature that does not cover it.
--
--   exceptions     '[]'          The payload's own default. An empty exception list is what a
--                                certificate with no exceptions carries, so this is the value the row
--                                would have held.
--   generated_at   created_at    The nearest honest value available, and load-bearing rather than
--                                decorative: certificate queries order by it, so a constant would
--                                collapse the ordering of every pre-existing row.
--   version        '1.0'         NOT the current version. These rows predate the current payload shape,
--                                and labelling them with the current version would assert a structure
--                                they do not have -- a reader would verify them under the current scheme
--                                and be told a genuine certificate was tampered with. An earlier marker
--                                says what is true: written by an earlier format, not verifiable under
--                                the current one.
--
-- NOTE ON unreached_data: it is not added here because this provider's current schema does not declare
-- it. If it is added to this provider later it must be NULLABLE and must NOT be backfilled with an empty
-- array -- the canonical form omits the property when absent, so storing '[]' would restore a non-null
-- empty list and the certificate would verify as a forgery on its way back out of the store.

ALTER TABLE "compliance"."erasure_certificates"
    ADD COLUMN IF NOT EXISTS exceptions JSONB NULL;

UPDATE "compliance"."erasure_certificates"
   SET exceptions = '[]'::jsonb
 WHERE exceptions IS NULL;

ALTER TABLE "compliance"."erasure_certificates"
    ADD COLUMN IF NOT EXISTS generated_at TIMESTAMPTZ NULL;

UPDATE "compliance"."erasure_certificates"
   SET generated_at = created_at
 WHERE generated_at IS NULL;

ALTER TABLE "compliance"."erasure_certificates"
    ADD COLUMN IF NOT EXISTS version VARCHAR(16) NULL;

UPDATE "compliance"."erasure_certificates"
   SET version = '1.0'
 WHERE version IS NULL;

-- Tightened only AFTER the backfill, so the statements above cannot fail on an existing row. All three
-- are NOT NULL in a freshly created schema and must end up that way here, or the verifier's column check
-- passes while the store's reads still meet a null.
ALTER TABLE "compliance"."erasure_certificates" ALTER COLUMN exceptions   SET NOT NULL;
ALTER TABLE "compliance"."erasure_certificates" ALTER COLUMN generated_at SET NOT NULL;
ALTER TABLE "compliance"."erasure_certificates" ALTER COLUMN version      SET NOT NULL;
