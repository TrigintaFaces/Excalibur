// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Data.CosmosDb.Diagnostics;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.CosmosDb;

/// <summary>
/// Process-local <see cref="IChangeFeedCheckpointStore"/> backed by a concurrent dictionary.
/// </summary>
/// <remarks>
/// This is the default registration. It is NOT durable across process restarts — it preserves the
/// pre-existing non-durable change-feed behavior so the durable-continuation feature is strictly
/// opt-in: register a persistent <see cref="IChangeFeedCheckpointStore"/> (e.g. Cosmos-container-backed)
/// to actually survive restarts. Safe for concurrent use.
/// <para>
/// Because shipping a *silently* non-durable default would re-create the advertised-but-inert bug the
/// durable feature fixes, this store emits a LOUD <see cref="LogLevel.Warning"/> once on
/// construction naming the consequence and the remedy
/// (<c>AddCosmosDbChangeFeedCheckpointStore</c>). When a durable store is registered it replaces this
/// default, so this store is never constructed and the warning never fires.
/// </para>
/// </remarks>
internal sealed partial class InMemoryChangeFeedCheckpointStore : IChangeFeedCheckpointStore
{
    private readonly ConcurrentDictionary<string, string> _checkpoints = new(StringComparer.Ordinal);
    private readonly ILogger<InMemoryChangeFeedCheckpointStore> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryChangeFeedCheckpointStore"/> class and emits a
    /// once-on-construction non-durable warning (the store is the registered fallback when no durable
    /// checkpoint store is configured).
    /// </summary>
    /// <param name="logger">
    /// The logger used to emit the non-durable warning. Optional so direct (non-DI) construction stays
    /// NRE-safe; defaults to <see cref="NullLogger{T}.Instance"/> (fail-open). The DI activator injects the
    /// real <see cref="ILogger{TCategoryName}"/> so the warning is observable on the configured pipeline.
    /// </param>
    public InMemoryChangeFeedCheckpointStore(ILogger<InMemoryChangeFeedCheckpointStore>? logger = null)
    {
        _logger = logger ?? NullLogger<InMemoryChangeFeedCheckpointStore>.Instance;
        LogNonDurableContinuation();
    }

    /// <inheritdoc />
    public Task<string?> LoadAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(subscriptionId);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_checkpoints.TryGetValue(subscriptionId, out var token) ? token : null);
    }

    /// <inheritdoc />
    public Task<CheckpointAdvanceOutcome> AdvanceAsync(
        string subscriptionId,
        string? expectedContinuationToken,
        string newContinuationToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(subscriptionId);
        ArgumentException.ThrowIfNullOrEmpty(newContinuationToken);
        if (expectedContinuationToken is { Length: 0 })
        {
            throw new ArgumentException(
                "An empty expected continuation token is not valid: pass null when no checkpoint is stored.",
                nameof(expectedContinuationToken));
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Each branch is one atomic dictionary operation: add only if absent, or replace only if the
        // stored token still equals the expected one.
        var advanced = expectedContinuationToken is null
            ? _checkpoints.TryAdd(subscriptionId, newContinuationToken)
            : _checkpoints.TryUpdate(subscriptionId, newContinuationToken, expectedContinuationToken);

        return Task.FromResult(advanced ? CheckpointAdvanceOutcome.Advanced : CheckpointAdvanceOutcome.Superseded);
    }

    [LoggerMessage(
        DataCosmosDbEventId.ChangeFeedDurabilityNonDurableWarning,
        LogLevel.Warning,
        "Change-feed continuation is NON-DURABLE (in-memory default) — checkpoints are lost on restart and "
        + "changes may be re-read from the beginning. Call AddCosmosDbChangeFeedCheckpointStore(...) to "
        + "enable durable continuation.")]
    private partial void LogNonDurableContinuation();
}
