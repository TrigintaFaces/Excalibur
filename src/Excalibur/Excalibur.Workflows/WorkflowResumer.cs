// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Workflows;

/// <summary>
/// Claims due instances from the index and runs one episode of each, each in its own service scope and
/// under the tenant recorded in its index entry. The pump and a serverless timer trigger share this body.
/// </summary>
internal sealed partial class WorkflowResumer(
    IWorkflowInstanceIndex index,
    IServiceScopeFactory scopes,
    WorkflowWorkerIdentity owner,
    IOptions<WorkflowOptions> options,
    ILogger<WorkflowResumer>? logger = null) : IWorkflowResumer
{
    private readonly ILogger _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <inheritdoc/>
    public async ValueTask<int> ResumeDueAsync(int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);

        // Claim only as many as can run now, so no lease expires while waiting in a queue.
        var claims = await index.ClaimDueAsync(owner.Value, max, options.Value.LeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        if (claims.Count == 0)
        {
            return 0;
        }

        var episodes = new Task[claims.Count];
        for (var i = 0; i < claims.Count; i++)
        {
            episodes[i] = RunAsync(claims[i], cancellationToken);
        }

        await Task.WhenAll(episodes).ConfigureAwait(false);
        return claims.Count;
    }

    private async Task RunAsync(WorkflowIndexClaim claim, CancellationToken cancellationToken)
    {
        // Off the caller's thread, so the episodes run concurrently.
        await Task.Yield();

        // The tenant comes from the claimed entry, never from whatever is ambient on the pump.
        using var tenantScope = TenantContextHolder.BeginStoredScope(claim.Key.TenantId);
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            try
            {
                var executor = scope.ServiceProvider.GetRequiredService<WorkflowExecutor>();
                await executor.RunEpisodeAsync(claim, start: null, rethrowEngineErrors: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogEpisodeFailed(claim.Key.InstanceId, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Workflow instance {InstanceId} episode failed outside the engine's own handling.")]
    private partial void LogEpisodeFailed(string instanceId, Exception exception);
}

/// <summary>
/// The hosted pump: on each tick of a <see cref="PeriodicTimer"/> over the registered
/// <see cref="TimeProvider"/>, resumes up to <see cref="WorkflowOptions.MaxConcurrentEpisodes"/> due
/// instances.
/// </summary>
internal sealed partial class WorkflowResumptionService(
    IWorkflowResumer resumer,
    IOptions<WorkflowOptions> options,
    TimeProvider timeProvider,
    ILogger<WorkflowResumptionService>? logger = null) : BackgroundService
{
    private readonly ILogger _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.PollInterval, timeProvider);
        try
        {
            do
            {
                try
                {
                    _ = await resumer.ResumeDueAsync(options.Value.MaxConcurrentEpisodes, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogPollFailed(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workflow pump could not claim due instances; it retries on the next tick.")]
    private partial void LogPollFailed(Exception exception);
}
