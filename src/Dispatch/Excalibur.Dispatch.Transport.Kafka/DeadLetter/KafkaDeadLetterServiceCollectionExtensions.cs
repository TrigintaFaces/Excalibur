// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Kafka dead letter queue services with the service collection.
/// </summary>
/// <remarks>
/// Each keyed manager owns a private reader and nontransactional writer. Named overloads use the matching
/// named Kafka, CloudEvent, and dead-letter options; no-name overloads retain unnamed options under key "default".
/// A global business producer override does not supply this writer. Confirmed dead-letter and replay
/// publications therefore do not depend on completion of a business producer transaction.
/// </remarks>
public static class KafkaDeadLetterServiceCollectionExtensions
{
	/// <summary>
	/// Adds Kafka dead letter queue support with the specified configuration.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> An optional action to configure the dead letter queue options. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// <para>
	/// Registers the <see cref="IDeadLetterQueueManager"/> implementation backed by Kafka topics.
	/// Dead letter topics follow the naming convention <c>{original-topic}.dead-letter</c> by default.
	/// </para>
	/// <para>
	/// Uses unnamed Kafka options for direct administration under service key <c>default</c>.
	/// For an inbound transport named <c>events</c>, use <c>AddKafkaDeadLetterQueue("events", ...)</c>
	/// to select that transport's matching named options. This also applies to a transport named <c>default</c>.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddLogging();
	/// services.Configure&lt;KafkaOptions&gt;(options =>
	/// {
	///     options.BootstrapServers = "localhost:9092";
	///     options.RequireTls = false; // Local plaintext broker only.
	///     options.Topic = "events";
	/// });
	/// services.AddKafkaDeadLetterQueue(dlq =>
	/// {
	///     dlq.TopicSuffix = ".dlq";
	///     dlq.ConsumerGroupId = "my-dlq-processor";
	///     dlq.MaxDeliveryAttempts = 3;
	/// });
	/// // Resolve IDeadLetterQueueManager with service key "default" from the built provider.
	/// </code>
	/// </example>
	public static IServiceCollection AddKafkaDeadLetterQueue(
		this IServiceCollection services,
		Action<KafkaDeadLetterOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		var options = services.AddOptions<KafkaDeadLetterOptions>().ValidateOnStart();
		if (configure is not null)
		{
			_ = options.Configure(configure);
		}
		return Register(services, "default", isLegacyUnnamed: true);
	}

	/// <summary>
	/// Adds Kafka dead letter queue support using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="KafkaDeadLetterOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddKafkaDeadLetterQueue(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);
		_ = services.AddOptions<KafkaDeadLetterOptions>().Bind(configuration).ValidateOnStart();
		return Register(services, "default", isLegacyUnnamed: true);
	}

	/// <summary>
	/// Adds Kafka dead letter queue support with the specified transport name and configuration.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="transportName"> The transport name used as the keyed service key. </param>
	/// <param name="configure"> An optional action to configure the dead letter queue options. </param>
	/// <returns> The service collection for chaining. </returns>
	public static IServiceCollection AddKafkaDeadLetterQueue(
		this IServiceCollection services,
		string transportName,
		Action<KafkaDeadLetterOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var optionsBuilder = services.AddOptions<KafkaDeadLetterOptions>(transportName)
			.ValidateOnStart();
		if (configure is not null)
		{
			_ = optionsBuilder.Configure(configure);
		}

		return Register(services, transportName, isLegacyUnnamed: false);
	}

	/// <summary>
	/// Adds Kafka dead letter queue support with the specified transport name using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="transportName">The transport name used as the keyed service key.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="KafkaDeadLetterOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddKafkaDeadLetterQueue(
		this IServiceCollection services,
		string transportName,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<KafkaDeadLetterOptions>(transportName)
			.Bind(configuration)
			.ValidateOnStart();

		return Register(services, transportName, isLegacyUnnamed: false);
	}

	private static IServiceCollection Register(IServiceCollection services, string transportName, bool isLegacyUnnamed)
	{
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<KafkaDeadLetterOptions>, KafkaDeadLetterOptionsValidator>());
		services.TryAddSingleton(static _ => new KafkaDeadLetterClientFactory());

		// Replace only this key's immutable mode. Existing providers retain their prior descriptor snapshot.
		_ = services.RemoveAllKeyed<KafkaDeadLetterRegistration>(transportName);
		_ = services.AddKeyedSingleton(transportName, new KafkaDeadLetterRegistration(
			isLegacyUnnamed ? Microsoft.Extensions.Options.Options.DefaultName : transportName, isLegacyUnnamed));
		services.TryAddKeyedSingleton<IDeadLetterQueueManager>(transportName,
			static (provider, key) => KafkaDeadLetterManagerFactory.Create(provider, (string)key!));
		return services;
	}

}
