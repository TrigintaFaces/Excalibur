// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Serialization.Protobuf;

using Google.Protobuf.Reflection;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Protobuf serialization support.
/// </summary>
public static class ProtobufSerializationExtensions
{
	/// <summary>
	/// Adds Protobuf as the binary serializer for internal persistence (Outbox, Inbox, Event Store).
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for method chaining. </returns>
	/// <remarks>
	/// <para>
	/// This is the single entry point for opting into Protobuf. It registers:
	/// </para>
	/// <list type="bullet">
	/// <item><description><see cref="ISerializer"/> — Protobuf serializer singleton.</description></item>
	/// <item><description>Serializer registry — Protobuf registered with ID <see cref="SerializerIds.Protobuf"/> and set as current.</description></item>
	/// </list>
	/// <para>
	/// <b>Usage:</b>
	/// </para>
	/// <code>
	/// services.AddProtobufSerializer();
	/// </code>
	/// <para>
	/// <b>Note:</b> JSON (System.Text.Json) is the default serializer.
	/// Call this method to opt into Protobuf for Google Cloud Platform and AWS interoperability.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode(ProtobufSerializer.ReflectionMessage)]
	[RequiresDynamicCode(ProtobufSerializer.ReflectionMessage)]
	public static IServiceCollection AddProtobufSerializer(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var serializer = new ProtobufSerializer();

		return services.SetCurrentSerializer(SerializerIds.Protobuf, serializer, "Protobuf");
	}

	/// <summary>
	/// Adds Protobuf as the binary serializer with custom options.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Configuration delegate for Protobuf serialization options. </param>
	/// <returns> The service collection for method chaining. </returns>
	[RequiresUnreferencedCode(ProtobufSerializer.ReflectionMessage)]
	[RequiresDynamicCode(ProtobufSerializer.ReflectionMessage)]
	public static IServiceCollection AddProtobufSerializer(
		this IServiceCollection services,
		Action<ProtobufSerializationOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new ProtobufSerializationOptions();
		configure(options);

		var serializer = new ProtobufSerializer(options);

		return services.SetCurrentSerializer(SerializerIds.Protobuf, serializer, "Protobuf");
	}

	/// <summary>
	/// Adds Protobuf as the binary serializer for the specified message types, without reflection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="messages">
	/// The descriptors of every message type serialized, typically each generated type's static
	/// <c>Descriptor</c> property. A type not listed is refused at serialization time.
	/// </param>
	/// <param name="configure"> An optional delegate to configure Protobuf serialization options. </param>
	/// <returns> The service collection for method chaining. </returns>
	/// <remarks>
	/// This is the overload to use in a trimmed or ahead-of-time published host: each parser is taken from
	/// its descriptor, so no generated type is inspected by reflection.
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddProtobufSerializer([OrderPlaced.Descriptor, OrderShipped.Descriptor]);
	/// </code>
	/// </example>
	public static IServiceCollection AddProtobufSerializer(
		this IServiceCollection services,
		IEnumerable<MessageDescriptor> messages,
		Action<ProtobufSerializationOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(messages);

		var options = new ProtobufSerializationOptions();
		configure?.Invoke(options);

		return services.SetCurrentSerializer(SerializerIds.Protobuf, new ProtobufSerializer(options, messages), "Protobuf");
	}
}
