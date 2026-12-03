// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.MongoDB;

using MongoDB.Bson;
using MongoDB.Driver;

using Shouldly;

using Tests.Shared.Conformance.Saga;
using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// Binds the MongoDB durable saga timeout store, resolved through <c>UseMongoDB</c>, to the shared claim kit
/// against a live MongoDB container. Never skipped: an unavailable container fails the arm.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "MongoDB")]
[Trait("Pattern", "STORE")]
public sealed class MongoDbSagaTimeoutStoreConformanceShould(MongoDbContainerFixture fixture)
	: SagaTimeoutStoreConformanceTestBase, IClassFixture<MongoDbContainerFixture>
{
	private ServiceProvider? _provider;

	/// <inheritdoc/>
	protected override async Task<ISagaTimeoutStore> CreateStoreAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("MongoDB container must be available - real-infra conformance is never skipped.");
		await MongoDbSagaTimeoutStoreDurableConformanceShould.ResetAsync(fixture).ConfigureAwait(false);
		var services = new ServiceCollection();
		MongoDbSagaTimeoutStoreDurableConformanceShould.Register(services, fixture, 120, saga => saga.WithTimeouts());
		_provider = services.BuildServiceProvider();
		return _provider.GetRequiredService<ISagaTimeoutStore>();
	}

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		if (_provider is not null) { await _provider.DisposeAsync().ConfigureAwait(false); }
		await MongoDbSagaTimeoutStoreDurableConformanceShould.ResetAsync(fixture).ConfigureAwait(false);
	}
}

/// <summary>
/// Binds the MongoDB durable saga timeout store to the durable kit (holds, timer recovery, leases judged by
/// the server's <c>$$NOW</c>) against a live MongoDB container.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "MongoDB")]
[Trait("Pattern", "STORE")]
public sealed class MongoDbSagaTimeoutStoreDurableConformanceShould(MongoDbContainerFixture fixture)
	: SagaTimeoutDurableStoreConformanceTestBase, IClassFixture<MongoDbContainerFixture>
{
	internal const string DatabaseName = "saga_timeout_conformance";

	internal static void Register(IServiceCollection services, MongoDbContainerFixture fixture, int leaseSeconds,
		Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UseMongoDB(mongo => mongo.ConnectionString(fixture.ConnectionString).DatabaseName(DatabaseName).CollectionName("sagas"));
			configureSaga(saga);
		}));
		services.PostConfigure<MongoDbSagaOptions>(options => options.TimeoutLeaseSeconds = leaseSeconds);
	}

	internal static async Task ResetAsync(MongoDbContainerFixture fixture)
	{
		var database = new MongoClient(fixture.ConnectionString).GetDatabase(DatabaseName);
		foreach (var collection in new[] { "sagas", "saga_timeout_scopes" })
		{
			_ = await database.GetCollection<BsonDocument>(collection).DeleteManyAsync(FilterDefinition<BsonDocument>.Empty).ConfigureAwait(false);
		}
	}

	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga) =>
		Register(services, fixture, leaseSeconds, configureSaga);

	/// <inheritdoc/>
	protected override Task InitializeStorageAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("MongoDB container must be available - real-infra conformance is never skipped.");
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => ResetAsync(fixture);

	/// <inheritdoc/>
	protected override async Task CorruptScopeAsync(string tenantId, string sagaKey)
	{
		var scopes = new MongoClient(fixture.ConnectionString).GetDatabase(DatabaseName).GetCollection<BsonDocument>("saga_timeout_scopes");
		var result = await scopes.UpdateOneAsync(
			new BsonDocument("_id", new BsonDocument { { "t", tenantId }, { "s", sagaKey } }),
			new BsonDocument("$set", new BsonDocument("doc", "{\"Timers\":5}"))).ConfigureAwait(false);
		result.MatchedCount.ShouldBe(1);
	}
}
