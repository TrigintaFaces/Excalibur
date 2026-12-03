// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using OpenSearch.Client;

namespace Excalibur.Data.OpenSearch;

/// <summary>
/// Provides extension methods for initializing OpenSearch resources during application startup.
/// </summary>
public static class HostExtensions
{
    /// <summary>
    /// Verifies OpenSearch connectivity during application startup by pinging the cluster.
    /// </summary>
    /// <param name="host">The application host.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="host"/> is null.</exception>
    /// <remarks>
    /// The clients pinged are the ones the host's stores use, found the way the stores find them: a client the
    /// application registered, as <see cref="IOpenSearchClient"/> or as <see cref="OpenSearchClient"/>, and otherwise
    /// the client each registered projection store builds from its own options. A host that registered projection
    /// stores and no client of its own is therefore checked against the nodes those stores are configured with.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown if an OpenSearch cluster is not reachable during startup verification, or if the host has no
    /// OpenSearch client to ask: a check that found nothing to check has verified nothing.
    /// </exception>
    public static async Task VerifyOpenSearchConnectivityAsync(this IHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var logger = services.GetService<ILogger<OpenSearchClient>>();

        // The same order the projection store resolves in, so the connection tested is the one that will be used.
        IOpenSearchClient[] clients = (services.GetService<IOpenSearchClient>() ?? services.GetService<OpenSearchClient>()) is { } registered
            ? [registered]
            : [.. services.GetKeyedServices<IOpenSearchClient>(KeyedService.AnyKey)];

        if (clients.Length == 0)
        {
            throw new InvalidOperationException(
                "No OpenSearch client is registered, so start-up connectivity could not be verified. Register an "
                + "OpenSearchClient, or your read models with AddOpenSearchProjections(...), before calling this.");
        }

        foreach (var client in clients)
        {
            if (await PingAsync(client).ConfigureAwait(false) is { } reason)
            {
                logger?.LogError("OpenSearch cluster is not reachable during startup verification.");
                throw new InvalidOperationException(
                    $"OpenSearch cluster is not reachable. Ensure the cluster is running and accessible. ({reason})");
            }
        }

        logger?.LogInformation("OpenSearch cluster connectivity verified successfully.");
    }

    // Null when the cluster answered; otherwise why it did not. A client configured to throw raises for an
    // unreachable node instead of returning an unsuccessful response, and both are the same answer here.
    private static async Task<string?> PingAsync(IOpenSearchClient client)
    {
        try
        {
            var response = await client.PingAsync(p => p).ConfigureAwait(false);
            return response.IsValid ? null : response.OriginalException?.Message ?? "the cluster returned an unsuccessful response";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }
}
