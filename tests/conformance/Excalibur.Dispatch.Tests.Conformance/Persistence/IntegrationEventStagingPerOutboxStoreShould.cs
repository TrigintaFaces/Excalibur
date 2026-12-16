// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Linq;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Implementation;
using Excalibur.EventSourcing.InMemory;
using Excalibur.Outbox;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Testcontainers.PostgreSql;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Tests.Conformance.Persistence;

/// <summary>
/// One scenario, every outbox store package: a host on DEFAULT configuration registers an event-sourced
/// repository and the store through its public registration, then saves an aggregate that raised an
/// integration event.
/// </summary>
/// <remarks>
/// <para>
/// The property: the event is staged (read back from the store), or the host is refused at start-up by a
/// message naming the store and the setting. It is never refused at the first save, and never saved while
/// the integration event goes nowhere.
/// </para>
/// <para>
/// Every arm builds a real <see cref="ServiceProvider"/> through the production registrations and runs the
/// start-up options validation the host runs. The refusal and the capability question are answered before any
/// I/O, so only the PostgreSQL arms need a server, and they run against a real container: never skipped.
/// </para>
/// <para>
/// RED input: the start-up check ignoring the default strategy (the polling stores then throw at the first
/// save), or ignoring a host whose outbox is a change-feed store (the save then succeeds and the event is
/// staged nowhere).
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class IntegrationEventStagingPerOutboxStoreShould(IntegrationEventStagingPostgresServer postgres)
	: IClassFixture<IntegrationEventStagingPostgresServer>
{
	public enum Outcome
	{
		Staged,
		RefusedAtStartUp,
		ThrewAtFirstSave,
		SavedAndStagedNowhere,
		NotRunNeedsInfrastructure,
	}

	[Theory]
	// These two offer IOutboxPreparer on default configuration, through the framework's default header metadata.
	// What they still need is a payload serializer to frame the event, and that one is irreducible: the payload
	// is the consumer's own event type, so no metadata for it can exist in this assembly. The refusal names the
	// line to add. A reason of "does not offer IOutboxPreparer" here would be the superseded expectation.
	[InlineData("InMemory", Outcome.RefusedAtStartUp, "no IPayloadSerializer")]
	[InlineData("SqlServer", Outcome.RefusedAtStartUp, "no IPayloadSerializer")]
	[InlineData("Postgres", Outcome.RefusedAtStartUp, "(PostgresOutboxStore) does not offer IOutboxPreparer")]
	[InlineData("Oracle", Outcome.RefusedAtStartUp, "(OracleOutboxStore) does not offer IOutboxPreparer")]
	[InlineData("MongoDb", Outcome.RefusedAtStartUp, "(MongoDbOutboxStore) does not offer IOutboxPreparer")]
	[InlineData("Redis", Outcome.RefusedAtStartUp, "(RedisOutboxStore) does not offer IOutboxPreparer")]
	[InlineData("Elasticsearch", Outcome.RefusedAtStartUp, "(ElasticsearchOutboxStore) does not offer IOutboxPreparer")]
	[InlineData("Marten", Outcome.RefusedAtStartUp, "(MartenOutboxStore) does not offer IOutboxPreparer")]
	[InlineData("CosmosDb", Outcome.RefusedAtStartUp, "change-feed store")]
	[InlineData("DynamoDb", Outcome.RefusedAtStartUp, "change-feed store")]
	[InlineData("Firestore", Outcome.RefusedAtStartUp, "change-feed store")]
	public async Task StageTheEventOrRefuseTheHostAtStartUp(string store, Outcome expected, string reason)
	{
		await using var provider = BuildHost(store, configureRepository: null);

		var (actual, detail) = await ObserveAsync(provider);

		actual.ShouldBe(expected, $"{store}: {detail}");
		if (expected == Outcome.RefusedAtStartUp)
		{
			// The reason is asserted, not only the refusal: this host also lacks a payload serializer, and a
			// refusal for that would pass an arm that only asked whether the host was refused.
			detail.ShouldContain(reason);
			detail.ShouldContain(nameof(EventSourcedRepositoryOptions.OutboxStagingStrategy));
			detail.ShouldContain(nameof(Widget));
			detail.ShouldContain(nameof(WidgetRenamed));
		}
	}

	/// <summary>
	/// LIVENESS, and the arm that keeps the start-up check from refusing hosts that work: a host whose registered
	/// event types include no integration event starts on default configuration over every store, and saves.
	/// RED input: refusing on the store's capability alone, without asking whether the host stores an
	/// integration event at all.
	/// </summary>
	[Theory]
	[InlineData("InMemory")]
	[InlineData("SqlServer")]
	[InlineData("Postgres")]
	[InlineData("Oracle")]
	[InlineData("MongoDb")]
	[InlineData("Redis")]
	[InlineData("Elasticsearch")]
	[InlineData("Marten")]
	[InlineData("CosmosDb")]
	[InlineData("DynamoDb")]
	[InlineData("Firestore")]
	public async Task StartAndSaveWhenNoIntegrationEventTypeIsRegistered(string store)
	{
		await using var provider = BuildHost(store, configureRepository: null, integrationEvents: false);

		StartUpRefusal(provider).ShouldBeNull();

		using var scope = provider.CreateScope();
		var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Widget, Guid>>();
		var widget = new Widget(Guid.NewGuid());
		widget.Count();
		_ = await repository.SaveAsync(widget, CancellationToken.None);
	}

	/// <summary>
	/// SAFETY at the save itself, with start-up validation not run: whatever the host was told at start-up, saving
	/// an aggregate that raised an integration event stages it or throws, on every store. It never succeeds while
	/// the event goes nowhere. RED input: the repository treating a change-feed outbox as no outbox.
	/// </summary>
	[Theory]
	[InlineData("InMemory")]
	[InlineData("SqlServer")]
	[InlineData("Postgres")]
	[InlineData("Oracle")]
	[InlineData("MongoDb")]
	[InlineData("Redis")]
	[InlineData("Elasticsearch")]
	[InlineData("Marten")]
	[InlineData("CosmosDb")]
	[InlineData("DynamoDb")]
	[InlineData("Firestore")]
	public async Task ThrowAtTheSaveInsteadOfStagingNowhereWhenStartUpValidationDidNotRun(string store)
	{
		// The options validators are removed, not merely left unrun: resolving a repository reads the options,
		// which runs them, so a host cannot reach the save with them registered.
		await using var provider = BuildHost(store, configureRepository: null, static services =>
			services.RemoveAll<IValidateOptions<EventSourcedRepositoryOptions>>(), validators: false);

		var (actual, detail) = await ObserveAsync(provider, validateAtStartUp: false);

		actual.ShouldBe(Outcome.ThrewAtFirstSave, $"{store}: {detail}");
		detail.ShouldContain("Nothing was saved");
	}

	/// <summary>
	/// LIVENESS: a host that chose a strategy its store can serve starts, on every store. Without this the
	/// start-up check is satisfied by refusing every host.
	/// </summary>
	[Theory]
	[InlineData("InMemory")]
	[InlineData("SqlServer")]
	[InlineData("Postgres")]
	[InlineData("Oracle")]
	[InlineData("MongoDb")]
	[InlineData("Redis")]
	[InlineData("Elasticsearch")]
	[InlineData("Marten")]
	[InlineData("CosmosDb")]
	[InlineData("DynamoDb")]
	[InlineData("Firestore")]
	public async Task StartWhenTheRepositoryChoseDeferredPublication(string store)
	{
		await using var provider = BuildHost(
			store, static options => options.OutboxStagingStrategy = OutboxStagingStrategy.Deferred);

		StartUpRefusal(provider).ShouldBeNull();
	}

	/// <summary>
	/// LIVENESS, end to end: the in-memory store offers the capability once generated outbox metadata
	/// serialization is registered, and then the default strategy stages the event, read back from the store.
	/// </summary>
	[Fact]
	public async Task StageTheEventOnTheDefaultStrategyOverAStoreThatCanPrepare()
	{
		await using var provider = BuildHost("InMemory", configureRepository: null, static services =>
		{
			_ = services.AddOutboxMetadataSerialization(new OutboxMetadataSerialization(static options => new WidgetJson(options)));
			_ = services.AddPluggableSerializer(
				SerializerIds.SystemTextJson, SystemTextJsonSerializer.Create(WidgetJson.Default), setAsCurrent: true);
		});

		var (actual, detail) = await ObserveAsync(provider);

		actual.ShouldBe(Outcome.Staged, detail);
	}

	/// <summary>
	/// The PostgreSQL store is asked what it can do without a connection being opened: with no server reachable
	/// the host still gets the start-up answer, not a connection failure. RED input: the store's connection
	/// owner opening a connection when it is created.
	/// </summary>
	[Fact]
	public async Task AnswerForPostgresWithoutOpeningAConnection()
	{
		await using var provider = BuildHost("PostgresUnreachable", configureRepository: null);

		var (actual, detail) = await ObserveAsync(provider);

		actual.ShouldBe(Outcome.RefusedAtStartUp, detail);
		detail.ShouldContain("(PostgresOutboxStore) does not offer IOutboxPreparer");
	}

	/// <summary>LIVENESS: event sourcing with no outbox at all is untouched by the check.</summary>
	[Fact]
	public async Task StartWithNoOutboxRegistered()
	{
		await using var provider = BuildHost(store: null, configureRepository: null);

		StartUpRefusal(provider).ShouldBeNull();
	}

	private static async Task<(Outcome Outcome, string Detail)> ObserveAsync(
		ServiceProvider provider, bool validateAtStartUp = true)
	{
		try
		{
			if (validateAtStartUp && StartUpRefusal(provider) is { } refusal)
			{
				return (Outcome.RefusedAtStartUp, refusal);
			}

			using var scope = provider.CreateScope();
			var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Widget, Guid>>();
			var widget = new Widget(Guid.NewGuid());
			widget.Rename("first");
			_ = await repository.SaveAsync(widget, CancellationToken.None);
		}
		// The property is "the save refused and persisted nothing", which every such refusal states in those
		// words. Matching one refusal's incidental phrasing instead would classify a NEW refusal on the same
		// path as missing infrastructure, which is how this arm last reported a pass it had not earned.
		catch (InvalidOperationException ex) when (ex.Message.Contains("Nothing was saved", StringComparison.Ordinal))
		{
			return (Outcome.ThrewAtFirstSave, ex.Message);
		}
		catch (Exception ex)
		{
			return (Outcome.NotRunNeedsInfrastructure, $"{ex.GetType().Name}: {ex.Message}");
		}

		if (provider.GetKeyedService<IOutboxStore>("default") is not { } outbox)
		{
			return (Outcome.SavedAndStagedNowhere, "the save succeeded and the repository was given no outbox store");
		}

		var staged = await outbox.GetUnsentMessagesAsync(10, CancellationToken.None);
		return staged.Any()
			? (Outcome.Staged, "read back from the store")
			: (Outcome.SavedAndStagedNowhere, "the save succeeded and the store holds no message");
	}

	// What the host's start-up options validation says about the repository options, or null.
	private static string? StartUpRefusal(ServiceProvider provider)
	{
		try
		{
			provider.GetService<IStartupValidator>()?.Validate();
			return null;
		}
		catch (Exception ex) when (ex is OptionsValidationException or AggregateException)
		{
			// Other options in the host may fail for reasons that are not this seam's; only the repository
			// options are read here.
			var failures = ex is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [ex];
			return failures.OfType<OptionsValidationException>()
				.Where(static f => f.OptionsType == typeof(EventSourcedRepositoryOptions))
				.Select(static f => string.Join(" ", f.Failures))
				.FirstOrDefault();
		}
	}

	private ServiceProvider BuildHost(
		string? store, Action<EventSourcedRepositoryOptions>? configureRepository, Action<IServiceCollection>? configureServices = null,
		bool integrationEvents = true, bool validators = true)
	{
		if (store == "Postgres")
		{
			postgres.DockerAvailable.ShouldBeTrue("the PostgreSQL arms run against a real server and are never skipped");
		}

		var services = new ServiceCollection();
		if (validators)
		{
			configureServices?.Invoke(services);
		}
		_ = services.AddLogging();
		// The serializer registers every event type its context carries, so a host with no integration event
		// needs a context without one.
		_ = services.AddAotEventSerializer(integrationEvents ? WidgetJson.Default : PlainWidgetJson.Default);
		_ = services.AddExcalibur(excalibur =>
		{
			_ = excalibur.AddEventSourcing(es =>
			{
				_ = es.UseInMemory();
				_ = es.RegisterEventTypes<WidgetCounted>();
				if (integrationEvents)
				{
					_ = es.RegisterEventTypes<WidgetRenamed>();
				}
				_ = es.AddRepository<Widget, Guid>(static id => new Widget(id), configureRepository);
			});

			if (store is not null)
			{
				_ = excalibur.AddOutbox(outbox => RegisterStore(outbox, store, store == "Postgres" ? postgres.ConnectionString : string.Empty));
			}
		});

		if (store == "Marten")
		{
			_ = services.AddSingleton<global::Marten.IDocumentStore>(
				static _ => global::Marten.DocumentStore.For("Host=localhost;Database=unused;Username=unused"));
		}

		if (!validators)
		{
			configureServices?.Invoke(services);
		}

		return services.BuildServiceProvider();
	}

	private static void RegisterStore(IOutboxBuilder outbox, string store, string postgresConnectionString)
	{
		_ = store switch
		{
			"InMemory" => outbox.UseInMemory(),
			"SqlServer" => outbox.UseSqlServer(sql => sql.ConnectionString(
				"Server=localhost,1;Database=unused;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=1")),
			"Postgres" => outbox.UsePostgres(pg => pg.ConnectionString(postgresConnectionString)),
			"PostgresUnreachable" => outbox.UsePostgres(pg => pg.ConnectionString(
				"Host=127.0.0.1;Port=1;Database=unused;Username=unused;Timeout=1;Pooling=false")),
			"Oracle" => outbox.UseOracle(oracle => oracle.ConnectionString("Data Source=localhost/unused;User Id=unused")),
			"MongoDb" => outbox.UseMongoDB(mongo => mongo.ConnectionString("mongodb://localhost:27017").DatabaseName("unused")),
			"Redis" => outbox.UseRedis(redis => redis.ConnectionString("localhost:6379,abortConnect=false")),
			"Elasticsearch" => outbox.UseElasticSearch(es => es.NodeUri(new Uri("http://localhost:9200"))),
			"Marten" => outbox.UseMarten(),
			"CosmosDb" => outbox.UseCosmosDb(cosmos => cosmos
				.Endpoint("https://localhost:8081/", "dW51c2Vk").DatabaseName("unused").ContainerName("unused")),
			"DynamoDb" => outbox.UseDynamoDb(dynamo => dynamo.ServiceUrl("http://localhost:8000").TableName("unused")),
			"Firestore" => outbox.UseFirestore(firestore => firestore.ProjectId("unused").EmulatorHost("localhost:8080")),
			_ => throw new ArgumentOutOfRangeException(nameof(store), store, "Unknown outbox store."),
		};
	}

	[MessageName("Conformance.WidgetRenamed")]
	internal sealed record WidgetRenamed(string Name) : DomainEvent, IIntegrationEvent;

	[MessageName("Conformance.WidgetCounted")]
	internal sealed record WidgetCounted : DomainEvent;

	[StreamName("Conformance.Widget")]
	internal sealed class Widget(Guid id) : AggregateRoot<Guid>(id)
	{
		public string Name { get; private set; } = string.Empty;

		public void Rename(string name) =>
			RaiseEvent(new WidgetRenamed(name) { Metadata = new Dictionary<string, object>() });

		public void Count() => RaiseEvent(new WidgetCounted { Metadata = new Dictionary<string, object>() });

		protected override bool ApplyEventInternal(IDomainEvent @event)
		{
			if (@event is WidgetRenamed renamed)
			{
				Name = renamed.Name;
			}

			return @event is WidgetRenamed or WidgetCounted;
		}
	}
}

/// <summary>A real PostgreSQL server for the PostgreSQL arms.</summary>
public sealed class IntegrationEventStagingPostgresServer : ContainerFixtureBase
{
	private PostgreSqlContainer? _container;

	public string ConnectionString => _container?.GetConnectionString()
		?? throw new InvalidOperationException("The PostgreSQL container did not start.");

	protected override async Task InitializeContainerAsync(CancellationToken cancellationToken)
	{
		_container = new PostgreSqlBuilder().WithImage("postgres:16-alpine").WithCleanUp(true).Build();
		await _container.StartAsync(cancellationToken).ConfigureAwait(false);
	}

	protected override async Task DisposeContainerAsync(CancellationToken cancellationToken)
	{
		if (_container is not null)
		{
			await _container.DisposeAsync().ConfigureAwait(false);
		}
	}
}

[JsonSerializable(typeof(IntegrationEventStagingPerOutboxStoreShould.WidgetRenamed))]
[JsonSerializable(typeof(IntegrationEventStagingPerOutboxStoreShould.WidgetCounted))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(string))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class WidgetJson : JsonSerializerContext;

[JsonSerializable(typeof(IntegrationEventStagingPerOutboxStoreShould.WidgetCounted))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(string))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class PlainWidgetJson : JsonSerializerContext;
