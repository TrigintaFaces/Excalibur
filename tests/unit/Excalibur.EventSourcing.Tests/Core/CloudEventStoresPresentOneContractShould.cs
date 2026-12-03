// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;
using Excalibur.EventSourcing.CosmosDb;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.DynamoDb;
using Excalibur.EventSourcing.Firestore;

namespace Excalibur.EventSourcing.Tests.Core;

/// <summary>
/// The Cosmos DB, DynamoDB and Firestore event stores present one store contract, <see cref="IEventStore"/>,
/// and expose everything else as a capability resolved through <see cref="IServiceProvider.GetService"/> on it.
/// </summary>
/// <remarks>
/// A second, parallel store contract (its own load, append, stored-event and append-result shapes) splits
/// every consumer and every decorator in two: telemetry, encryption, tenant scoping and erasure apply to
/// <see cref="IEventStore"/>, so a caller of the parallel contract bypassed all of them. The arms resolve
/// through the shipped registrations and inspect what a consumer can reach.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class CloudEventStoresPresentOneContractShould
{
	public static TheoryData<string> Providers => new() { "cosmosdb", "dynamodb", "firestore" };

	// SAFETY: the registration publishes no event-store contract other than IEventStore.
	[Theory]
	[MemberData(nameof(Providers))]
	public void RegisterNoSecondEventStoreContract(string provider)
	{
		var services = Compose(provider);

		var contracts = services
			.Select(static d => d.ServiceType)
			.Where(static t => t.IsInterface && t.Name.EndsWith("EventStore", StringComparison.Ordinal))
			.Distinct()
			.Select(static t => t.FullName)
			.ToList();

		contracts.ShouldBe([typeof(IEventStore).FullName], ignoreOrder: true);
	}

	// SAFETY: the store type itself implements no second store contract a consumer could cast to.
	[Theory]
	[MemberData(nameof(Providers))]
	public void ImplementNoSecondEventStoreContract(string provider)
	{
		var storeType = StoreType(provider);

		storeType.GetInterfaces()
			.Where(static i => i.Namespace == "Excalibur.Data.CloudNative" && i.Name.Contains("EventStore", StringComparison.Ordinal))
			.Select(static i => i.Name)
			.ShouldBe([nameof(ICloudNativeEventStoreChangeFeed)]);
	}

	// LIVENESS: the change feed is still reachable, as a capability of IEventStore.
	[Theory]
	[MemberData(nameof(Providers))]
	public void ExposeTheChangeFeedAsAnEventStoreCapability(string provider)
	{
		var storeType = StoreType(provider);

		typeof(IEventStore).IsAssignableFrom(storeType).ShouldBeTrue();
		typeof(ICloudNativeEventStoreChangeFeed).IsAssignableFrom(storeType).ShouldBeTrue();
		storeType.GetMethod(nameof(IServiceProvider.GetService), [typeof(Type)]).ShouldNotBeNull();
	}

	// The change feed does not drive the projection daemon, and that is stated as a startup refusal rather
	// than discovered as a host that processes nothing: these stores register no global stream reader.
	[Theory]
	[MemberData(nameof(Providers))]
	public void RefuseAsyncProjectionProcessingAtStartup(string provider)
	{
		var services = Compose(provider, enableProjectionProcessing: true);
		using var built = services.BuildServiceProvider();

		var refusals = built.GetServices<IStartupPrerequisiteValidator>()
			.Select(static v => Record.Exception(v.Validate))
			.OfType<InvalidOperationException>()
			.ToList();

		refusals.ShouldContain(static e => e.Message.Contains(nameof(Excalibur.EventSourcing.Queries.IGlobalStreamQuery), StringComparison.Ordinal));
	}

	private static Type StoreType(string provider) => provider switch
	{
		"cosmosdb" => typeof(CosmosDbEventStore),
		"dynamodb" => typeof(DynamoDbEventStore),
		"firestore" => typeof(FirestoreEventStore),
		_ => throw new ArgumentOutOfRangeException(nameof(provider)),
	};

	private static ServiceCollection Compose(string provider, bool enableProjectionProcessing = false)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		var builder = new ExcaliburEventSourcingBuilder(services);
		if (enableProjectionProcessing)
		{
			_ = builder.EnableProjectionProcessing();
		}

		_ = provider switch
		{
			"cosmosdb" => builder.UseCosmosDb(static c => c.ConnectionString("AccountEndpoint=https://localhost:8081/;AccountKey=dGVzdA==")),
			"dynamodb" => builder.UseDynamoDb(static db => db.ServiceUrl("http://localhost:8000").TableName("events")),
			"firestore" => builder.UseFirestore(static f => f.ProjectId("test-project")),
			_ => throw new ArgumentOutOfRangeException(nameof(provider)),
		};

		return services;
	}
}
