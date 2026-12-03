// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch.Persistence;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// An Elasticsearch inbox entry whose holder never returned is re-admitted once its processing timeout
/// passes, and not before. Real Elasticsearch container.
/// </summary>
[Collection(ElasticsearchInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Elasticsearch")]
[Trait("Component", "Inbox")]
public sealed class ElasticsearchInboxStoreCrashedHolderShould(ElasticsearchInboxStoreContainerFixture fixture)
{
	[Fact]
	public async Task ProcessACrashedHoldersMessageExactlyOnceAfterTheTimeout()
	{
		fixture.DockerAvailable.ShouldBeTrue("Elasticsearch is required; never skipped. " + fixture.InitializationError);
		var store = new ElasticsearchInboxStore(
			fixture.Client,
			Options.Create(new ElasticsearchInboxOptions
			{
				IndexName = $"{fixture.IndexName}-crash-{Guid.NewGuid():N}",
				RefreshPolicy = ElasticsearchRefreshPolicy.WaitFor,
			}),
			NullLogger<ElasticsearchInboxStore>.Instance,
			new ConformanceAmbientTenantContext());

		await InboxCrashedHolderRecovery.RunAsync(store).ConfigureAwait(false);
	}
}
