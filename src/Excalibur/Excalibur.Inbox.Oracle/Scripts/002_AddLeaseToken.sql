-- Stop all inbox writers before applying this migration and deploying the new provider.
-- Existing live leases retain their expiry and remain exclusive until it passes.
-- Customize the table name if the store does not use the default table.
WHENEVER SQLERROR EXIT FAILURE ROLLBACK

DECLARE
    existing_columns PLS_INTEGER;
BEGIN
    SELECT COUNT(*) INTO existing_columns FROM user_tab_columns
    WHERE table_name = 'INBOX_MESSAGES' AND column_name = 'LEASETOKEN';
    IF existing_columns = 0 THEN
        EXECUTE IMMEDIATE 'ALTER TABLE INBOX_MESSAGES ADD (LeaseToken VARCHAR2(32) NULL)';
    END IF;
END;
/
