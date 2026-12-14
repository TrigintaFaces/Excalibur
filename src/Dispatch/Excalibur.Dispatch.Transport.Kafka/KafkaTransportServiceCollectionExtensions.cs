// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Builders;
using Excalibur.Dispatch.Transport.Diagnostics;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Kafka transport with the service collection.
/// </summary>
/// <remarks>
/// <para>
/// This class provides the single entry point for Kafka transport configuration.
/// </para>
/// <para>
/// Use <see cref="AddKafkaTransport(IServiceCollection, string, Action{IKafkaTransportBuilder})"/>
/// to register a named Kafka transport with full fluent configuration support.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// services.AddKafkaTransport("events", kafka =>
/// {
///     kafka.BootstrapServers("localhost:9092")
///          .UseSchemaRegistry(registry => registry.Url = "http://localhost:8081")
///          .ConfigureProducer(producer => producer.Acks(KafkaAckLevel.All))
///          .ConfigureConsumer(consumer => consumer.GroupId("my-group"))
///          .MapTopic&lt;OrderCreated&gt;("orders-topic");
/// });
/// </code>
/// </example>
public static class KafkaTransportServiceCollectionExtensions
{
	/// <summary>
	/// The default transport name when none is specified.
	/// </summary>
	public const string DefaultTransportName = "kafka";

	/// <summary>
	/// Adds a Kafka transport with the specified name and configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="name">The transport name for multi-transport routing.</param>
	/// <param name="configure">The transport configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="name"/> is null, empty, or whitespace.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This is the primary entry point for Kafka transport configuration.
	/// It provides access to all fluent builder APIs for producer, consumer, and schema registry configuration.
	/// </para>
	/// <para>
	/// Named transports support multi-transport routing scenarios where different message
	/// types are routed to different Kafka clusters or configurations.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Named transport for multi-transport scenarios
	/// services.AddKafkaTransport("events", kafka =>
	/// {
	///     kafka.BootstrapServers("broker1:9092,broker2:9092")
	///          .ConfigureProducer(producer => producer.Acks(KafkaAckLevel.All))
	///          .MapTopic&lt;OrderCreated&gt;("orders-topic");
	/// });
	///
	/// services.AddKafkaTransport("analytics", kafka =>
	/// {
	///     kafka.BootstrapServers("analytics-cluster:9092")
	///          .MapTopic&lt;MetricEvent&gt;("metrics-topic");
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddKafkaTransport(
		this IServiceCollection services,
		string name,
		Action<IKafkaTransportBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(configure);

		// Create and configure options via builder
		var transportOptions = new KafkaTransportOptions { Name = name };
		var builder = new KafkaTransportBuilder(transportOptions);
		configure(builder);


		// Preserve the legacy unnamed callback and apply it to this endpoint's named options too.
		// Core producer-option copies are registered later and keep their existing precedence.
		if (builder.CloudEventsConfigure is not null)
		{
			_ = services.AddOptions<KafkaCloudEventOptions>(name)
				.Configure(builder.CloudEventsConfigure)
				.ValidateOnStart();
			_ = services.AddOptions<KafkaCloudEventOptions>()
				.Configure(builder.CloudEventsConfigure)
				.ValidateOnStart();
		}

		// Serialization is the application's choice, so no transport registers a serializer -- but every
		// transport message bus requires one. State the requirement here so a host missing it stops at
		// start-up naming the call that fixes it, rather than failing to activate the bus.
		// Serialization is the application's choice, so no transport registers a serializer -- but every
		// transport message bus requires one. State the requirement here so a host missing it stops at
		// start-up naming the call that fixes it, rather than failing to activate the bus.
		_ = services.RequirePayloadSerializer();

		// Register core Kafka services
		RegisterKafkaServices(services, transportOptions);

		// Register the transport adapter with the transport factory
		RegisterTransportAdapter(services, name);

		// Register ITransportSubscriber with telemetry decorator
		KafkaTransportReceiveRegistration.RegisterSubscriber(services, name, transportOptions);

		// Route the rich ITransportSender/ITransportReceiver classes through DI so they are
		// reachable on the AddKafkaTransport path instead of orphaned (shared-seam wiring).
		KafkaTransportReceiveRegistration.RegisterTransportSenderReceiver(services, name, transportOptions);

		return services;
	}

	/// <summary>
	/// Adds a Kafka transport with the default name and configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The transport configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This overload uses the default transport name "kafka".
	/// Use the named overload for multi-transport scenarios.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Single transport scenario with default name
	/// services.AddKafkaTransport(kafka =>
	/// {
	///     kafka.BootstrapServers("localhost:9092")
	///          .ConfigureConsumer(consumer => consumer.GroupId("my-group"));
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddKafkaTransport(
		this IServiceCollection services,
		Action<IKafkaTransportBuilder> configure)
	{
		return services.AddKafkaTransport(DefaultTransportName, configure);
	}

	/// <summary>
	/// Registers the core Kafka services with the service collection.
	/// </summary>
	private static void RegisterKafkaServices(
		IServiceCollection services,
		KafkaTransportOptions transportOptions)
	{
		var transportName = transportOptions.Name ?? DefaultTransportName;

		// NAMED, so two named Kafka transports in one container no longer write the same options
		// instance and silently discard the first one's configuration.
		//
		// The delegate is applied to the unnamed instance as well, because several types in this
		// package take IOptions<KafkaOptions> in their constructors and would otherwise resolve an
		// unconfigured object the moment the options became named - a silent failure worse than the
		// one being fixed. The unnamed instance keeps its existing last-registration-wins behaviour;
		// what changes is that anything resolving BY NAME now gets its own transport's values.
		void ConfigureKafkaOptions(KafkaOptions kafkaOptions)
		{
			{
				kafkaOptions.BootstrapServers = transportOptions.BootstrapServers;
				kafkaOptions.SecurityProtocol = transportOptions.SecurityProtocol;
				kafkaOptions.RequireTls = transportOptions.RequireTls;

				if (transportOptions.ConsumerOptions is not null)
				{
					kafkaOptions.ConsumerGroup = transportOptions.ConsumerOptions.GroupId;
					kafkaOptions.Consumer.EnableAutoCommit = transportOptions.ConsumerOptions.EnableAutoCommit;
					kafkaOptions.Consumer.AutoCommitIntervalMs = (int)transportOptions.ConsumerOptions.AutoCommitInterval.TotalMilliseconds;
					kafkaOptions.Consumer.SessionTimeoutMs = (int)transportOptions.ConsumerOptions.SessionTimeout.TotalMilliseconds;
					kafkaOptions.Consumer.MaxPollIntervalMs = (int)transportOptions.ConsumerOptions.MaxPollInterval.TotalMilliseconds;
					kafkaOptions.Consumer.MaxBatchSize = transportOptions.ConsumerOptions.MaxBatchSize;
					kafkaOptions.Consumer.AutoOffsetReset = transportOptions.ConsumerOptions.AutoOffsetReset switch
					{
						KafkaOffsetReset.Earliest => "earliest",
						KafkaOffsetReset.Latest => "latest",
						_ => "latest",
					};

					foreach (var config in transportOptions.ConsumerOptions.AdditionalConfig)
					{
						kafkaOptions.AdditionalConfig[config.Key] = config.Value;
					}
				}

				if (transportOptions.ProducerOptions is not null)
				{
					kafkaOptions.AdditionalConfig["client.id"] = transportOptions.ProducerOptions.ClientId;

					foreach (var config in transportOptions.ProducerOptions.AdditionalConfig)
					{
						kafkaOptions.AdditionalConfig[config.Key] = config.Value;
					}
				}
			}
		}

		// PostConfigure, not Configure. Configure delegates run in registration order, so a consumer who sets
		// ConnectionStringName in their own Configure AFTER calling AddKafkaTransport would have it read
		// before it was written and silently get the default address. PostConfigure runs after every
		// Configure for these options, whoever registered them, which is the only ordering that makes the
		// option work regardless of where the consumer sets it. IConfiguration arrives as a dependency rather
		// than being resolved inside, which keeps this off any reflective binding path.
		_ = services.AddOptions<KafkaOptions>(transportName)
			.Configure(ConfigureKafkaOptions)
			.PostConfigure<IServiceProvider>(ResolveBootstrapServersFromConnectionName)
			.ValidateOnStart();
		_ = services.AddOptions<KafkaOptions>()
			.Configure(ConfigureKafkaOptions)
			.PostConfigure<IServiceProvider>(ResolveBootstrapServersFromConnectionName)
			.ValidateOnStart();

		static void ResolveBootstrapServersFromConnectionName(
			KafkaOptions kafkaOptions, IServiceProvider serviceProvider)
		{
			if (string.IsNullOrWhiteSpace(kafkaOptions.ConnectionStringName))
			{
				return;
			}

			// IServiceProvider, not IConfiguration, as the dependency. PostConfigure<TDep> resolves its
			// dependency with GetRequiredService, so taking IConfiguration directly would make configuration
			// MANDATORY for every consumer who registers this transport -- including one composing a bare
			// ServiceCollection, who would get "No service for type IConfiguration has been registered"
			// merely for calling AddKafkaTransport. Configuration is only genuinely required when a
			// connection name was set, so it is resolved here and only on that path.
			var configuration = serviceProvider.GetService<IConfiguration>()
				?? throw new InvalidOperationException(
					"The Kafka transport sets ConnectionStringName to "
					+ $"'{kafkaOptions.ConnectionStringName}', but no IConfiguration is registered to resolve "
					+ "it from. Register configuration, or set BootstrapServers directly.");

			kafkaOptions.BootstrapServers = TransportConnectionString.Require(
				configuration, kafkaOptions.ConnectionStringName, "Kafka");
		}

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<KafkaOptions>, KafkaOptionsValidator>());

		// Configure CloudEventOptions from transport options
		void ConfigureCloudEventOptions(KafkaCloudEventOptions cloudEventOptions)
		{
			{
				if (transportOptions.ProducerOptions is not null)
				{
					cloudEventOptions.Producer.CompressionType = transportOptions.ProducerOptions.CompressionType;
					cloudEventOptions.Producer.AcknowledgmentLevel = transportOptions.ProducerOptions.Acks;
					cloudEventOptions.Producer.EnableIdempotentProducer = transportOptions.ProducerOptions.EnableIdempotence;
					cloudEventOptions.Producer.EnableTransactions = transportOptions.ProducerOptions.EnableTransactions;
					cloudEventOptions.Producer.TransactionalId = transportOptions.ProducerOptions.TransactionalId;
				}

				if (transportOptions.ConsumerOptions is not null)
				{
					cloudEventOptions.ConsumerGroupId = transportOptions.ConsumerOptions.GroupId;
					cloudEventOptions.OffsetReset = transportOptions.ConsumerOptions.AutoOffsetReset;
				}
			}
		}

		_ = services.AddOptions<KafkaCloudEventOptions>(transportName).Configure(ConfigureCloudEventOptions).ValidateOnStart();
		_ = services.AddOptions<KafkaCloudEventOptions>().Configure(ConfigureCloudEventOptions).ValidateOnStart();

		services.TryAddSingleton(sp => sp.GetRequiredService<IOptionsMonitor<KafkaCloudEventOptions>>().Get(transportName));

		KafkaNamedMessageBusRegistration.Register(services, transportName, transportOptions.TopicMappings);

		// Register the Kafka consumer used by the transport subscriber/receiver, and the progress
		// tracker its rebalance handlers and the receiver settle through.
		RegisterConsumer(services, transportName, transportOptions);

		// The bus is published keyed by transport name only (see the named registration above). An unkeyed
		// registration by implementation type served nobody, and a container validated on build rejected it
		// before the serializer prerequisite check could name the remedy.

		// Register schema registry services if enabled
		if (transportOptions.SchemaRegistry is not null)
		{
			transportOptions.SchemaRegistryRegistration?.Invoke(
				services, transportOptions.Name ?? DefaultTransportName, transportOptions.SchemaRegistry);
		}
	}

	/// <summary>
	/// Registers the Kafka consumer used by the transport subscriber and receiver, together with the
	/// per-partition progress tracker they settle through.
	/// </summary>
	/// <remarks>
	/// The tracker is shared between the consumer's rebalance handlers and the transport receiver: the
	/// handlers are the only place that observes a revoke and the assignment that follows it, and the
	/// receiver is where a settlement arrives. Joining the two is what makes a receipt issued before a
	/// handover unable to settle the position of whoever owns the partition afterwards, so both must
	/// resolve the same instance.
	/// </remarks>
	/// <param name="services">The service collection to register into.</param>
	/// <param name="transportName">The named transport whose options configure the consumer.</param>
	/// <param name="transportOptions">The configured topic mappings.</param>
	private static void RegisterConsumer(IServiceCollection services, string transportName, KafkaTransportOptions transportOptions)
	{
		services.TryAddSingleton<KafkaPartitionProgress>();
		services.TryAddSingleton(static _ => new DefaultConsumerProvenance());

		// The subscriber resolves IConsumer<string, byte[]> from DI (see RegisterSubscriber); without this
		// registration, resolving the keyed ITransportSubscriber throws because no consumer is registered.
		// The consumer carries the configured GroupId and manual-commit policy (EnableAutoCommit defaults
		// to false) so it consumes from a real broker.
		services.TryAddSingleton<IConsumer<string, byte[]>>(sp =>
		{
			var provenance = sp.GetRequiredService<DefaultConsumerProvenance>();
			var kafkaOptions = sp.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(transportName);
			var config = KafkaConsumerConfigBuilder.Build(kafkaOptions);

			var rebalanceLogger = sp.GetRequiredService<ILoggerFactory>()
				.CreateLogger("Excalibur.Dispatch.Transport.Kafka.KafkaConsumerRebalance");
			var builder = new ConsumerBuilder<string, byte[]>(config);
			KafkaConsumerRebalance.Configure(builder, rebalanceLogger, sp.GetRequiredService<KafkaPartitionProgress>());

			var consumer = builder.Build();
			provenance.CreatedConsumer = consumer;
			return consumer;
		});

		services.TryAddSingleton(sp =>
		{
			// Resolve the one raw registration first: container disposal then drains this session before
			// disposing a factory-owned handle. There is deliberately no disposable forwarding alias.
			var consumer = sp.GetRequiredService<IConsumer<string, byte[]>>();
			var options = sp.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(transportName);
			var provenance = sp.GetRequiredService<DefaultConsumerProvenance>();
			return new KafkaConsumerSession(
				consumer,
				sp.GetRequiredService<KafkaPartitionProgress>(),
				KafkaTransportReceiveRegistration.ReceiveTopics(transportOptions, options.Topic),
				transportOptions.ConsumerOptions?.GroupId ?? transportName,
				sp.GetRequiredService<ILogger<KafkaConsumerSession>>(),
				closeConsumer: ReferenceEquals(provenance.CreatedConsumer, consumer));
		});
	}

	/// <summary>Records only the exact handle constructed by this provider's default transport factory.</summary>
	private sealed class DefaultConsumerProvenance
	{
		// This is an identity witness, not an additional disposable owner or a native-service alias.
		public object? CreatedConsumer { get; set; }
	}

	/// <summary>
	/// Registers Confluent Schema Registry services with the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="transportName">The transport name for keyed services.</param>
	/// <param name="options">The Schema Registry configuration options.</param>
	[RequiresUnreferencedCode(KafkaSchemaRegistryBuilderExtensions.ReflectionMessage)]
	[RequiresDynamicCode(KafkaSchemaRegistryBuilderExtensions.ReflectionMessage)]
	internal static void RegisterSchemaRegistryServices(
		IServiceCollection services,
		string transportName,
		ConfluentSchemaRegistryOptions options)
	{
		services.TryAddSingleton(options);

		// Register memory cache for caching decorator
		services.TryAddSingleton<IMemoryCache, MemoryCache>();

		// Register the Confluent Schema Registry client
		services.TryAddSingleton<ConfluentSchemaRegistryClient>();

		// Register caching options
		var cachingOptions = new CachingSchemaRegistryOptions { MaxCacheSize = options.MaxCachedSchemas, CacheCompatibilityResults = true };
		services.TryAddSingleton(cachingOptions);

		// Register ISchemaRegistryClient with or without caching decorator based on options
		if (options.CacheSchemas)
		{
			// Register with caching decorator
			services.TryAddSingleton<ISchemaRegistryClient>(sp =>
			{
				var inner = sp.GetRequiredService<ConfluentSchemaRegistryClient>();
				var cache = sp.GetRequiredService<IMemoryCache>();
				var cacheOptions = sp.GetRequiredService<CachingSchemaRegistryOptions>();
				var logger = sp.GetRequiredService<ILogger<CachingSchemaRegistryClient>>();
				return new CachingSchemaRegistryClient(inner, cache, cacheOptions, logger);
			});
		}
		else
		{
			// Register without caching decorator
			services.TryAddSingleton<ISchemaRegistryClient>(static sp => sp.GetRequiredService<ConfluentSchemaRegistryClient>());
		}

		// Register subject name strategy based on configuration
		services.TryAddSingleton(sp =>
		{
			var schemaOptions = sp.GetRequiredService<ConfluentSchemaRegistryOptions>();
			return schemaOptions.CreateSubjectNameStrategy();
		});

		// Register schema type resolver
		services.TryAddSingleton<ISchemaTypeResolver, DefaultSchemaTypeResolver>();

		// Register Confluent serializer as keyed service for this transport
		_ = services.AddKeyedSingleton<IConfluentFormatSerializer>(
			transportName,
			(sp, _) => new ConfluentJsonSerializer(
				sp.GetRequiredService<ISchemaRegistryClient>(),
				sp.GetRequiredService<ILogger<ConfluentJsonSerializer>>()));

		// Register Confluent deserializer as keyed service for this transport
		_ = services.AddKeyedSingleton<IConfluentFormatDeserializer>(
			transportName,
			(sp, _) => new ConfluentJsonDeserializer(
				sp.GetRequiredService<ISchemaTypeResolver>(),
				sp.GetRequiredService<ISubjectNameStrategy>(),
				sp.GetRequiredService<ILogger<ConfluentJsonDeserializer>>()));
	}

	/// <summary>
	/// Registers the transport adapter with the transport factory.
	/// </summary>
	private static void RegisterTransportAdapter(
		IServiceCollection services,
		string name)
	{
		// Create adapter options from transport options
		var adapterOptions = new KafkaTransportAdapterOptions { Name = name };

		_ = services.AddMetrics();
		TransportMeter.TryAddTo(services);

		// Register the transport adapter in DI for direct injection
		_ = services.AddSingleton(sp =>
		{
			var logger = sp.GetRequiredService<ILogger<KafkaTransportAdapter>>();
			var messageBus = sp.GetRequiredKeyedService<KafkaMessageBus>(name);
			return new KafkaTransportAdapter(logger, messageBus, sp, adapterOptions);
		});

		// Register as a keyed service for multi-transport scenarios
		_ = services.AddKeyedSingleton(name, (sp, _) =>
		{
			var logger = sp.GetRequiredService<ILogger<KafkaTransportAdapter>>();
			var messageBus = sp.GetRequiredKeyedService<KafkaMessageBus>(name);
			return new KafkaTransportAdapter(logger, messageBus, sp, adapterOptions);
		});

		// Register factory in TransportRegistry for lifecycle management
		// Uses keyed service resolution to support multi-transport scenarios
		var registry = ServiceCollectionTransportExtensions.GetOrCreateTransportRegistry(services);
		registry.RegisterTransportFactory(
			name,
			KafkaTransportAdapter.TransportTypeName,
			Excalibur.Dispatch.Transport.TransportLocality.Remote,
			sp => sp.GetRequiredKeyedService<KafkaTransportAdapter>(name));

		// Ensure hosted service lifecycle manager is registered (idempotent)
		_ = services.AddTransportAdapterLifecycle();
	}
}
