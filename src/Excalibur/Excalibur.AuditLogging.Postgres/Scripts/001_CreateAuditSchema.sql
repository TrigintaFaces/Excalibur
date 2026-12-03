-- PostgreSQL Audit Store Provisioning Script
-- Creates the audit schema and tables for Excalibur.AuditLogging.Postgres
-- Provides tamper-evident hash-chain audit logging
--
-- Idempotent: every statement guards with IF NOT EXISTS, so the script may be re-run.
--
-- The identifiers below are the provider defaults (PostgresAuditOptions: schema "audit",
-- table "audit_events"). If you override SchemaName or TableName, apply the same overrides here.

CREATE SCHEMA IF NOT EXISTS "audit";

-- Main audit events table.
-- Column names and types mirror exactly what PostgresAuditStore reads and writes; the store issues
-- snake_case columns and aliases them back to PascalCase on read.
CREATE TABLE IF NOT EXISTS "audit"."audit_events" (
    -- Identity and ordering. sequence_number is generated and returned by the INSERT; it is the
    -- chain's ordering key: verification sorts on it ALONE, because the chain is linked in insertion
    -- order. Paging sorts on (timestamp, sequence_number) instead -- a caller asks the trail WHEN
    -- something happened, and timestamp is caller-supplied, so the two orders are not the same order.
    -- BIGSERIAL is non-transactional: a rolled-back write consumes a number permanently, and this is
    -- one counter for the whole table, so every partition sees the others' numbers as gaps. A gap is
    -- therefore never evidence of deletion; linkage is what detects that.
    sequence_number         BIGSERIAL   NOT NULL,
    event_id                TEXT        NOT NULL,

    -- Event classification
    event_type              INTEGER     NOT NULL,
    action                  TEXT        NOT NULL,
    outcome                 INTEGER     NOT NULL,
    timestamp               TIMESTAMPTZ NOT NULL,

    -- Actor. actor_id holds the actor in the clear or, under field encryption, its ciphertext, which differs
    -- on every write and is never indexed. actor_id_hash is what an actor lookup matches: an HMAC-SHA256 of
    -- the actor id under a key derived for the row's tenant, written by the store on every insert, and
    -- actor_id_hash_key_id names the audit signing key it was derived from, so a lookup after a key rotation
    -- still finds the rows indexed before it. Both are NULL only on a row written before the index existed.
    actor_id                TEXT        NULL,
    actor_id_hash           BYTEA       NULL,
    actor_id_hash_key_id    TEXT        NULL,
    actor_type              TEXT        NULL,

    -- Resource
    resource_id             TEXT        NULL,
    resource_type           TEXT        NULL,
    resource_classification INTEGER     NULL,

    -- Tenancy. NOT NULL with the untenanted sentinel as the default so the tenant predicate can
    -- never meet a NULL: a nullable tenant column makes `tenant_id = @TenantId` fail OPEN for
    -- legacy rows, because NULL = anything is never true and the row escapes the scope entirely.
    -- The store still reads through COALESCE(tenant_id, @UntenantedSentinel) so it remains correct
    -- against a table provisioned before this default existed.
    --
    -- No COLLATE clause is needed for correctness here: PostgreSQL equality on a deterministic
    -- collation is byte-wise, so 'Acme' and 'acme' are distinct tenants exactly as the .NET side's
    -- Ordinal comparison requires. Do NOT provision this column with a nondeterministic
    -- (case-insensitive) collation -- that would silently merge two tenants into one scope.
    tenant_id               VARCHAR(64)        NOT NULL DEFAULT '__untenanted__',

    application_name        TEXT        NULL,

    -- Correlation and origin
    correlation_id          TEXT        NULL,
    session_id              TEXT        NULL,
    ip_address              TEXT        NULL,
    user_agent              TEXT        NULL,
    reason                  TEXT        NULL,

    -- Free-form payload. Written with an explicit ::jsonb cast by the store.
    metadata                JSONB       NULL,

    -- Tamper-evident hash chain. previous_event_hash is NULL only for the genesis event of a chain.
    previous_event_hash     TEXT        NULL,
    event_hash              TEXT        NULL,

    CONSTRAINT pk_audit_events PRIMARY KEY (sequence_number),

    -- event_id is the store's public identifier and its duplicate-rejection key: StoreAsync relies
    -- on a unique violation here to refuse a replayed event id.
    CONSTRAINT uq_audit_events_event_id UNIQUE (event_id)
);

-- Additive upgrade for tables created before the actor index. Safe to re-run.
ALTER TABLE "audit"."audit_events" ADD COLUMN IF NOT EXISTS actor_id_hash BYTEA NULL;
ALTER TABLE "audit"."audit_events" ADD COLUMN IF NOT EXISTS actor_id_hash_key_id TEXT NULL;
DROP INDEX IF EXISTS "audit"."ix_audit_events_actor_id_hash_timestamp";

-- Replaced by the index over actor_id_hash: an index over randomized ciphertext answers no lookup.
DROP INDEX IF EXISTS "audit"."ix_audit_events_actor_id_timestamp";

-- Indexes for the query patterns the store actually issues.
CREATE INDEX IF NOT EXISTS ix_audit_events_timestamp
    ON "audit"."audit_events" (timestamp DESC);

-- Every read is tenant-scoped first, then time-ordered, so the tenant term leads the composite.
CREATE INDEX IF NOT EXISTS ix_audit_events_tenant_id_timestamp
    ON "audit"."audit_events" (tenant_id, timestamp DESC);

CREATE INDEX IF NOT EXISTS ix_audit_events_application_name_timestamp
    ON "audit"."audit_events" (application_name, timestamp DESC);

-- The key id leads, so the same index serves the per-key seek, the list of keys a lookup must hash under,
-- and the check for unindexed rows.
CREATE INDEX IF NOT EXISTS ix_audit_events_actor_index
    ON "audit"."audit_events" (actor_id_hash_key_id, actor_id_hash, timestamp DESC);

CREATE INDEX IF NOT EXISTS ix_audit_events_resource_id_timestamp
    ON "audit"."audit_events" (resource_id, timestamp DESC);

CREATE INDEX IF NOT EXISTS ix_audit_events_correlation_id
    ON "audit"."audit_events" (correlation_id);

CREATE INDEX IF NOT EXISTS ix_audit_events_event_type_timestamp
    ON "audit"."audit_events" (event_type, timestamp DESC);

CREATE INDEX IF NOT EXISTS ix_audit_events_resource_classification_timestamp
    ON "audit"."audit_events" (resource_classification, timestamp DESC);

-- Chain verification walks in sequence order within a tenant.
CREATE INDEX IF NOT EXISTS ix_audit_events_tenant_id_sequence_number
    ON "audit"."audit_events" (tenant_id, sequence_number);

-- Retention sweeps delete by cutoff.
CREATE INDEX IF NOT EXISTS ix_audit_events_timestamp_cleanup
    ON "audit"."audit_events" (timestamp);
