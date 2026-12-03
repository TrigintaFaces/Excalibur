// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Serialization.Avro;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Avro serialization support.
/// </summary>
public static class AvroSerializationExtensions
{
	/// <summary>
	/// Adds Avro as the binary serializer for internal persistence (Outbox, Inbox, Event Store).
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for method chaining. </returns>
	/// <remarks>
	/// <para>
	/// This is the single entry point for opting into Avro. It registers:
	/// </para>
	/// <list type="bullet">
	/// <item><description><see cref="ISerializer"/> — Avro serializer singleton.</description></item>
	/// <item><description>Serializer registry — Avro registered with ID <see cref="SerializerIds.Avro"/> and set as current.</description></item>
	/// </list>
	/// <para>
	/// <b>Usage:</b>
	/// </para>
	/// <code>
	/// services.AddAvroSerializer();
	/// </code>
	/// <para>
	/// <b>Note:</b> JSON (System.Text.Json) is the default serializer.
	/// Call this method to opt into Avro for schema-based binary serialization
	/// optimized for streaming and Kafka scenarios.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Apache.Avro compiles schemas at run time and creates ISpecificRecord instances by reflection, so this serializer does not run trimmed or under Native AOT.")]
	[RequiresDynamicCode("Apache.Avro compiles schemas at run time, so this serializer does not run under Native AOT.")]
	public static IServiceCollection AddAvroSerializer(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var serializer = new AvroSerializer();

		return services.SetCurrentSerializer(SerializerIds.Avro, serializer, "Avro");
	}

	/// <summary>
	/// Adds Avro as the binary serializer with custom options.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Configuration delegate for Avro serialization options. </param>
	/// <returns> The service collection for method chaining. </returns>
	[RequiresUnreferencedCode("Apache.Avro compiles schemas at run time and creates ISpecificRecord instances by reflection, so this serializer does not run trimmed or under Native AOT.")]
	[RequiresDynamicCode("Apache.Avro compiles schemas at run time, so this serializer does not run under Native AOT.")]
	public static IServiceCollection AddAvroSerializer(
		this IServiceCollection services,
		Action<AvroSerializationOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new AvroSerializationOptions();
		configure(options);

		var serializer = new AvroSerializer(options);

		return services.SetCurrentSerializer(SerializerIds.Avro, serializer, "Avro");
	}
}
