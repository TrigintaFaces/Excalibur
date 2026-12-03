// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Inbox.ElasticSearch;

/// <summary>
/// Creates or checks the inbox index when the host starts, so an index the store cannot use stops the host
/// before a message is received rather than failing one message at a time afterwards.
/// </summary>
/// <remarks>
/// An index with the wrong mapping has the same answer every time it is asked, so it fails start-up. An
/// Elasticsearch that cannot be reached does not: it is logged and the host starts, because the store makes the
/// same check before its first write or search, and refusing to start on an unreachable dependency turns a brief
/// outage into a restart loop.
/// </remarks>
internal sealed class InboxIndexInitializer(
	ElasticsearchClient client,
	IOptions<ElasticsearchInboxOptions> options,
	ILogger<InboxIndexInitializer> logger) : IHostedService
{
	/// <inheritdoc />
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		var index = options.Value.IndexName;
		string? unusable;
		try
		{
			unusable = await InboxIndex.EnsureAsync(client, index, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// Once per process, at start-up: not a path where a generated logging method earns its event id.
			logger.LogWarning(
				ex,
				"Inbox index '{Index}' could not be created or checked at start-up; the store checks it again before its first write or search",
				index);
			return;
		}

		if (unusable is not null)
		{
			throw new InvalidOperationException(unusable);
		}
	}

	/// <inheritdoc />
	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
