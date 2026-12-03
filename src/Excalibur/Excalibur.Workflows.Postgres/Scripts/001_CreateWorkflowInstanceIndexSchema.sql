-- PostgreSQL Schema for Excalibur.Workflows.Postgres
-- Version: 1.0
--
-- Creates the table required by the durable workflow instance index: which workflow instances are
-- unfinished, when each is next due, and which worker holds the lease on it. The store never creates
-- this table at runtime: run this script against the target database before the first workflow starts.
--
-- Table and schema names are configurable. This script uses the defaults:
--
--     PostgresWorkflowInstanceIndexOptions.SchemaName = "public"
--     PostgresWorkflowInstanceIndexOptions.TableName  = "workflow_instance_index"
--
-- If you override either of those, rename the corresponding object below to match.
--
-- The PRIMARY KEY (tenant_id, instance_id) is load-bearing: it is what makes creating an instance an
-- insert that a second creator cannot repeat, so a second StartAsync for the same instance can never
-- reset the fencing token. Every claim, renewal, release and wake is a conditional UPDATE that compares
-- against the server's own clock (now()), never a client clock.
--
-- The script is idempotent and also migrates: re-running it against a table an earlier version created adds
-- what that table lacks (the visibility columns and the listing index) and changes nothing else. Rows that
-- predate the migration report the migration instant as their creation time and no recorded outcome.

CREATE TABLE IF NOT EXISTS public.workflow_instance_index (
    -- A component of the instance's identity, never a filter over it, and never defaulted: the same
    -- instance id under two tenants is two instances. COLLATE "C" compares bytes, so 'Acme' and 'acme'
    -- and 'acme ' are three tenants.
    tenant_id      TEXT COLLATE "C" NOT NULL,
    instance_id    TEXT COLLATE "C" NOT NULL,
    workflow_name  TEXT NOT NULL,

    -- 0 = Active, 1 = Terminal, 2 = Suspended. Only an active entry is ever claimed.
    status         SMALLINT NOT NULL,

    -- When the instance is next due, by the server's clock. NULL = only a wake makes it due.
    next_wake_at   TIMESTAMPTZ NULL,

    owner          TEXT COLLATE "C" NULL,
    lease_until    TIMESTAMPTZ NULL,

    -- Incremented by every claim; renew and release succeed only for the (owner, fencing_token) holding it.
    fencing_token  BIGINT NOT NULL,

    -- Incremented by every wake. A release writes the caller's wake time only when it is unchanged since
    -- the claim, so a signal admitted during an episode is never lost to that episode's release.
    wake_seq       BIGINT NOT NULL,

    -- Visibility (IWorkflowStoreAdmin): when the entry was created and ended, by the server's clock, and
    -- how it ended (a WorkflowStatus value), recorded with the terminal release.
    created_at     TIMESTAMPTZ NOT NULL,
    ended_at       TIMESTAMPTZ NULL,
    outcome        SMALLINT NULL,

    CONSTRAINT pk_workflow_instance_index PRIMARY KEY (tenant_id, instance_id)
);

-- Migration from a table created by an earlier version of this script.
ALTER TABLE public.workflow_instance_index ADD COLUMN IF NOT EXISTS created_at TIMESTAMPTZ NOT NULL DEFAULT now();
ALTER TABLE public.workflow_instance_index ADD COLUMN IF NOT EXISTS ended_at   TIMESTAMPTZ NULL;
ALTER TABLE public.workflow_instance_index ADD COLUMN IF NOT EXISTS outcome    SMALLINT NULL;

-- The pump's claim: active, due, earliest first.
CREATE INDEX IF NOT EXISTS ix_workflow_instance_index_due
    ON public.workflow_instance_index (next_wake_at)
    WHERE status = 0;

-- The admin listing: one tenant's instances, newest first.
CREATE INDEX IF NOT EXISTS ix_workflow_instance_index_listing
    ON public.workflow_instance_index (tenant_id, created_at DESC);
