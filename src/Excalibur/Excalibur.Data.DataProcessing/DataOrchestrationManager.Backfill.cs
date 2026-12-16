// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;
using System.Text;
using Excalibur.Data.DataProcessing.Requests;

namespace Excalibur.Data.DataProcessing;

public sealed partial class DataOrchestrationManager
{
    /// <inheritdoc />
    public async Task<Guid> AddDataTaskForRecordTypeAsync(string recordType, BackfillWindow window,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordType);
        ArgumentNullException.ThrowIfNull(window);
        var identity = Encoding.UTF8.GetBytes(window.OperationId.ToString("N") + "\0" + recordType);
        var taskId = new Guid(SHA256.HashData(identity).AsSpan(0, 16));
        var options = _configuration.Value;
        await ResiliencePolicy.ExecuteAsync(async () =>
        {
            var request = new InsertBackfillDataTask(taskId, recordType, window, options,
                DbTimeouts.RegularTimeoutSeconds, cancellationToken);
            using var connection = _connectionFactory();
            _ = await connection.Ready().ResolveAsync(request).ConfigureAwait(false);
            LogDataTaskQueued(taskId, recordType, options.QualifiedTableName, connection.Database,
                System.Transactions.Transaction.Current?.TransactionInformation.LocalIdentifier ?? "none");
        }).ConfigureAwait(false);
        return taskId;
    }
}
