-- Stop all inbox and atomic outbox/inbox writers before applying this migration.
-- Apply before deploying the new binaries; mixed old/new writers are unsupported.
-- Existing records remain recovery-visible (None = 0); no outcome is inferred from retry counts.
-- Customize the schema/table name if the store does not use the default table.
WHENEVER SQLERROR EXIT FAILURE ROLLBACK

DECLARE
    column_count NUMBER;
BEGIN
    SELECT COUNT(*) INTO column_count FROM user_tab_columns
    WHERE table_name = 'INBOX_MESSAGES' AND column_name = 'RECOVERYDISPOSITION';
    IF column_count = 0 THEN
        EXECUTE IMMEDIATE 'ALTER TABLE INBOX_MESSAGES ADD (RecoveryDisposition NUMBER(10) DEFAULT 0 NOT NULL)';
    END IF;
END;
/
