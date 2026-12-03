// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.DynamoDb;
using Excalibur.Inbox.DynamoDb;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// A DynamoDB inbox entry whose holder never returned is re-admitted once its processing timeout passes,
/// and not before. Real LocalStack DynamoDB.
/// </summary>
[Collection(DynamoDbInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "DynamoDb")]
[Trait("Component", "Inbox")]
public sealed class DynamoDbInboxStoreCrashedHolderShould(DynamoDbInboxStoreContainerFixture fixture)
{
	[Fact]
	public async Task ProcessACrashedHoldersMessageExactlyOnceAfterTheTimeout()
	{
		fixture.DockerAvailable.ShouldBeTrue("LocalStack DynamoDB is required; never skipped. " + fixture.InitializationError);
		var table = $"{fixture.TableName}_crash_{Guid.NewGuid():N}";
		var store = new DynamoDbInboxStore(
			fixture.Client,
			Options.Create(new DynamoDbInboxOptions
			{
				TableName = table,
				CreateTableIfNotExists = true,
				DefaultTtlSeconds = 0,
				Connection = new DynamoDbConnectionOptions { ServiceUrl = fixture.ServiceUrl },
			}),
			NullLogger<DynamoDbInboxStore>.Instance,
			new ConformanceAmbientTenantContext());
		try
		{
			await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
			await InboxCrashedHolderRecovery.RunAsync(store).ConfigureAwait(false);
		}
		finally
		{
			await fixture.DeleteTableAsync(table, CancellationToken.None).ConfigureAwait(false);
		}
	}
}
