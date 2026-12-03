-- Signature replay records for Excalibur.Security.SqlServer.
-- Apply once per database. If you change SchemaName or TableName in SqlServerSignatureReplayStoreOptions,
-- change the names below to match.

IF OBJECT_ID(N'[dbo].[signature_replay]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[signature_replay]
    (
        [replay_key] NVARCHAR(128) NOT NULL,
        [token]      NVARCHAR(64)  NOT NULL,
        [consumed]   BIT           NOT NULL,
        [expires_at] DATETIME2(7)  NOT NULL,
        CONSTRAINT [PK_signature_replay] PRIMARY KEY CLUSTERED ([replay_key])
    );

    CREATE NONCLUSTERED INDEX [IX_signature_replay_expires_at] ON [dbo].[signature_replay] ([expires_at]);
END
