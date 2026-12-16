// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using Dapper;

namespace Excalibur.Data.DataProcessing.Requests;

/// <summary>Enqueues a stable backfill identity without resetting existing progress.</summary>
[NoTenantTerm(TenantConfinement.NoTenantDimension,
    "The orchestration queue has no tenant column. Backfill identity is the operation and processor name; consumers include tenant identity in their coverage and write contracts.")]
internal sealed class InsertBackfillDataTask : DataRequest<int>
{
    internal InsertBackfillDataTask(Guid taskId, string recordType, BackfillWindow window,
        DataProcessingOptions options, int timeout, CancellationToken cancellationToken)
    {
        var sql = $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            BEGIN TRY
            INSERT INTO {options.QualifiedTableName}
                (DataTaskId, CreatedAt, RecordType, Attempts, MaxAttempts, FetchCursor, ProcessedCursor,
                 BackfillOperationId, BackfillCutoffUtc, BackfillFromUtc)
            SELECT @DataTaskId, @CreatedAt, @RecordType, 0, @MaxAttempts, NULL, NULL,
                   @OperationId, @CutoffUtc, @FromUtc
            WHERE NOT EXISTS
                (SELECT 1 FROM {options.QualifiedTableName} WITH (UPDLOCK, HOLDLOCK) WHERE DataTaskId=@DataTaskId);
            IF EXISTS (SELECT 1 FROM {options.QualifiedTableName} WHERE DataTaskId=@DataTaskId AND
                (RecordType COLLATE Latin1_General_100_BIN2 <> @RecordType COLLATE Latin1_General_100_BIN2
                 OR BackfillOperationId IS NULL OR BackfillOperationId <> @OperationId
                 OR BackfillCutoffUtc IS NULL OR BackfillCutoffUtc <> @CutoffUtc
                 OR BackfillFromUtc <> @FromUtc
                 OR (BackfillFromUtc IS NULL AND @FromUtc IS NOT NULL)
                 OR (BackfillFromUtc IS NOT NULL AND @FromUtc IS NULL)))
                THROW 51002, 'The backfill operation already has a different persisted window or record type.', 1;
            COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                THROW;
            END CATCH;
            """;
        var createdAt = DateTimeOffset.UtcNow;
        var parameters = new DynamicParameters();
        parameters.Add("DataTaskId", taskId);
        parameters.Add("CreatedAt", createdAt);
        parameters.Add("RecordType", recordType);
        parameters.Add("MaxAttempts", options.MaxAttempts);
        parameters.Add("OperationId", window.OperationId);
        parameters.Add("CutoffUtc", window.CutoffUtc);
        parameters.Add("FromUtc", window.FromUtc, DbType.DateTimeOffset);
        Command = CreateCommand(sql, parameters: parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
        ResolveAsync = connection => DataTaskCommandExecutor.ExecuteAsync(connection, Command, command =>
        {
            DataTaskCommandExecutor.Add(command, "DataTaskId", DbType.Guid, taskId);
            DataTaskCommandExecutor.Add(command, "CreatedAt", DbType.DateTimeOffset, createdAt);
            DataTaskCommandExecutor.Add(command, "RecordType", DbType.String, recordType);
            DataTaskCommandExecutor.Add(command, "MaxAttempts", DbType.Int32, options.MaxAttempts);
            DataTaskCommandExecutor.Add(command, "OperationId", DbType.Guid, window.OperationId);
            DataTaskCommandExecutor.Add(command, "CutoffUtc", DbType.DateTimeOffset, window.CutoffUtc);
            DataTaskCommandExecutor.Add(command, "FromUtc", DbType.DateTimeOffset, window.FromUtc);
        });
    }
}
