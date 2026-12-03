-- PostgreSQL schema for the Excalibur.Saga.Postgres durable timeout store.
--
-- One row per saga scope (tenant, saga). The row's document holds every pending timeout of that saga with
-- its claim, lease and failure-hold state, plus the timer-recovery receiver authority, so each store
-- operation is one conditional UPDATE of one row. The scalar columns are derived from the document on every
-- write and exist only so the claim, due and held queries can find rows without reading documents.
--
-- Object names match PostgresSagaOptions.Schema and PostgresSagaOptions.TimeoutTableName ("dispatch",
-- "saga_timeout_scopes"); adjust the identifiers below if you override them. The store does not create
-- this table, and refuses to start hosted timeout delivery until it exists.

CREATE SCHEMA IF NOT EXISTS dispatch;

CREATE TABLE IF NOT EXISTS dispatch.saga_timeout_scopes (
    -- Byte-wise collation: tenant and saga identifiers that differ only in case are different scopes.
    tenant_id     text        COLLATE "C" NOT NULL,
    saga_key      text        COLLATE "C" NOT NULL,

    -- Optimistic concurrency token; every write is conditional on the value it read.
    version       bigint      NOT NULL,

    -- Earliest due instant of any pending timeout, held or not (due reads).
    min_due       timestamptz NULL,
    -- Earliest due instant of a pending timeout that is neither claimed nor held (claim discovery).
    claimable_due timestamptz NULL,
    -- Earliest lease expiry of a claimed, unheld timeout, compared with now() (claim takeover).
    lease_expiry  timestamptz NULL,
    -- Number of timeouts held after a failure (held-failure queries).
    held_count    integer     NOT NULL DEFAULT 0,

    document      jsonb       NOT NULL,

    CONSTRAINT pk_saga_timeout_scopes PRIMARY KEY (tenant_id, saga_key)
);

CREATE INDEX IF NOT EXISTS ix_saga_timeout_scopes_claimable_due
    ON dispatch.saga_timeout_scopes (claimable_due) WHERE claimable_due IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_saga_timeout_scopes_lease_expiry
    ON dispatch.saga_timeout_scopes (lease_expiry) WHERE lease_expiry IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_saga_timeout_scopes_min_due
    ON dispatch.saga_timeout_scopes (min_due) WHERE min_due IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_saga_timeout_scopes_held
    ON dispatch.saga_timeout_scopes (tenant_id) WHERE held_count > 0;
