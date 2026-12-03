// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Stores.MongoDb;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Driver;

namespace Excalibur.Integration.Tests.Compliance;

/// <summary>
/// The configured collection prefix decides which collections the MongoDB compliance store writes, on a
/// real server. The store composes each collection name from the prefix, so the option has no call site of
/// its own to observe; this is the observation.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "MongoDb")]
public sealed class MongoDbComplianceCollectionPrefixShould(MongoDbContainerFixture fixture)
	: IClassFixture<MongoDbContainerFixture>
{
	/// <summary>The shipped default is unchanged: collections are created under <c>dispatch_</c>.</summary>
	[Fact]
	public async Task Create_collections_under_the_default_prefix()
	{
		var database = "compliance_prefix_" + Guid.NewGuid().ToString("N");

		var names = await CollectionsWrittenAsync(database, configure: null);

		names.ShouldBe(["dispatch_consent_records", "dispatch_erasure_logs"], ignoreOrder: true);
	}

	/// <summary>A configured prefix moves every collection, and nothing is written under the default.</summary>
	[Fact]
	public async Task Create_collections_under_the_configured_prefix()
	{
		var database = "compliance_prefix_" + Guid.NewGuid().ToString("N");

		var names = await CollectionsWrittenAsync(database, o => o.CollectionPrefix = "acme_");

		names.ShouldBe(["acme_consent_records", "acme_erasure_logs"], ignoreOrder: true);
	}

	/// <summary>The store that wrote under a prefix reads back from it, and a store on another prefix does not.</summary>
	[Fact]
	public async Task Read_only_from_the_configured_prefix()
	{
		fixture.DockerAvailable.ShouldBeTrue("MongoDB must be available - this arm is never skipped");
		var database = "compliance_prefix_" + Guid.NewGuid().ToString("N");
		using var acme = CreateStore(database, o => o.CollectionPrefix = "acme_");
		using var other = CreateStore(database, o => o.CollectionPrefix = "other_");
		await acme.StoreConsentAsync(
			new ConsentRecord { SubjectId = "subject-1", Purpose = "marketing" }, TestContext.Current.CancellationToken);

		(await acme.GetConsentAsync("subject-1", "marketing", TestContext.Current.CancellationToken)).ShouldNotBeNull();
		(await other.GetConsentAsync("subject-1", "marketing", TestContext.Current.CancellationToken)).ShouldBeNull();
	}

	private async Task<List<string>> CollectionsWrittenAsync(string database, Action<MongoDbComplianceOptions>? configure)
	{
		fixture.DockerAvailable.ShouldBeTrue("MongoDB must be available - this arm is never skipped");
		var token = TestContext.Current.CancellationToken;
		using (var store = CreateStore(database, configure))
		{
			await store.StoreConsentAsync(new ConsentRecord { SubjectId = "subject-1", Purpose = "marketing" }, token);
			await store.StoreErasureLogAsync("subject-1", "erased", DateTimeOffset.UtcNow, token);
		}

		// Read the server's own catalogue with an independent client, not the store under test.
		var client = new MongoClient(fixture.ConnectionString);
		var cursor = await client.GetDatabase(database).ListCollectionNamesAsync(cancellationToken: token);
		return await cursor.ToListAsync(token);
	}

	private MongoDbComplianceStore CreateStore(string database, Action<MongoDbComplianceOptions>? configure)
	{
		var options = new MongoDbComplianceOptions { ConnectionString = fixture.ConnectionString, DatabaseName = database };
		configure?.Invoke(options);
		return new MongoDbComplianceStore(
			Options.Create(options), UntenantedContext.Instance, NullLogger<MongoDbComplianceStore>.Instance);
	}
}
