// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Enables the Confluent Schema Registry on a Kafka transport.
/// </summary>
/// <remarks>
/// The schema registry path serializes and deserializes message payloads with reflection-based
/// <c>System.Text.Json</c> and generates JSON schemas from CLR types at run time, so these methods carry
/// <see cref="RequiresUnreferencedCodeAttribute"/> and <see cref="RequiresDynamicCodeAttribute"/>. A Kafka
/// transport that does not call them carries neither requirement.
/// </remarks>
public static class KafkaSchemaRegistryBuilderExtensions
{
	internal const string ReflectionMessage =
		"The Confluent Schema Registry path serializes message payloads with reflection-based System.Text.Json and "
		+ "generates JSON schemas from CLR types at run time, which trimming and Native AOT cannot analyze.";

	/// <summary>
	/// Enables the Confluent Schema Registry with the specified options.
	/// </summary>
	/// <param name="builder">The Kafka transport builder.</param>
	/// <param name="configure">An optional action to configure the schema registry options.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <example>
	/// <code>
	/// kafka.UseSchemaRegistry(registry =>
	/// {
	///     registry.Url = "http://localhost:8081";
	///     registry.Schema.DefaultCompatibility = CompatibilityMode.Backward;
	/// });
	/// </code>
	/// </example>
	[RequiresUnreferencedCode(ReflectionMessage)]
	[RequiresDynamicCode(ReflectionMessage)]
	public static IKafkaTransportBuilder UseSchemaRegistry(
		this IKafkaTransportBuilder builder,
		Action<ConfluentSchemaRegistryOptions>? configure = null)
	{
		var options = Enable(builder);
		configure?.Invoke(options);
		return builder;
	}

	/// <summary>
	/// Enables the Confluent Schema Registry using a fluent builder.
	/// </summary>
	/// <param name="builder">The Kafka transport builder.</param>
	/// <param name="configure">The schema registry configuration action.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <example>
	/// <code>
	/// kafka.UseConfluentSchemaRegistry(registry =>
	/// {
	///     registry.SchemaRegistryUrl("http://localhost:8081")
	///             .SubjectNameStrategy(SubjectNameStrategy.TopicName)
	///             .CompatibilityMode(CompatibilityMode.Backward);
	/// });
	/// </code>
	/// </example>
	[RequiresUnreferencedCode(ReflectionMessage)]
	[RequiresDynamicCode(ReflectionMessage)]
	public static IKafkaTransportBuilder UseConfluentSchemaRegistry(
		this IKafkaTransportBuilder builder,
		Action<IConfluentSchemaRegistryBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(configure);

		configure(new ConfluentSchemaRegistryBuilder(Enable(builder)));
		return builder;
	}

	[RequiresUnreferencedCode(ReflectionMessage)]
	[RequiresDynamicCode(ReflectionMessage)]
	private static ConfluentSchemaRegistryOptions Enable(IKafkaTransportBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		if (builder is not KafkaTransportBuilder kafka)
		{
			throw new ArgumentException(
				"The schema registry can only be enabled on the builder supplied by AddKafkaTransport.", nameof(builder));
		}

		var options = new ConfluentSchemaRegistryOptions();
		kafka.Options.SchemaRegistry = options;
		kafka.Options.SchemaRegistryRegistration = Microsoft.Extensions.DependencyInjection.KafkaTransportServiceCollectionExtensions.RegisterSchemaRegistryServices;
		return options;
	}
}
