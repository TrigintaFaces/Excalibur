// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows.Tests;

/// <summary>Drives the workflow pump's body from a test, through the real registered resumer.</summary>
internal static class WorkflowTestHosting
{
    /// <summary>Makes an engine-condition retry due at once, so a test can resume without waiting.</summary>
    public static IServiceCollection RetryEngineErrorsImmediately(this IServiceCollection services) =>
        services.Configure<WorkflowOptions>(o => o.EngineErrorRetryDelay = TimeSpan.Zero);

    /// <summary>Runs one episode of every due instance, as the hosted pump's tick does.</summary>
    public static async Task<int> ResumeDueAsync(this IServiceProvider provider) =>
        await provider.GetRequiredService<IWorkflowResumer>().ResumeDueAsync(16, CancellationToken.None);

    /// <summary>
    /// Claims the one due instance and runs its episode as the pump would, but rethrows an engine
    /// condition instead of logging it, so a test can assert what the episode refused.
    /// </summary>
    public static async Task ResumeOneAndRethrowAsync(this IServiceProvider provider)
    {
        var index = provider.GetRequiredService<IWorkflowInstanceIndex>();
        var claims = await index.ClaimDueAsync("test-worker", 1, TimeSpan.FromMinutes(1), CancellationToken.None);
        claims.Count.ShouldBe(1, "exactly one instance should be due");
        using var tenant = Excalibur.Dispatch.TenantContextHolder.BeginScope(claims[0].Key.TenantId);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowExecutor>()
            .RunEpisodeAsync(claims[0], start: null, rethrowEngineErrors: true, CancellationToken.None);
    }
}
