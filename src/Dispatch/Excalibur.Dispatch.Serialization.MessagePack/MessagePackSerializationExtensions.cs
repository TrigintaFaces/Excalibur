// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Serialization.MessagePack;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering MessagePack serialization support.
/// </summary>
public static class MessagePackSerializationExtensions
{
	/// <summary>
	/// Adds MessagePack as the binary serializer for internal persistence (Outbox, Inbox, Event Store).
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for method chaining. </returns>
	/// <remarks>
	/// <para>
	/// This is the single entry point for opting into MessagePack. It registers:
	/// </para>
	/// <list type="bullet">
	/// <item><description><see cref="ISerializer"/> — MessagePack serializer singleton.</description></item>
	/// <item><description>Serializer registry — MessagePack registered with ID <see cref="SerializerIds.MessagePack"/> and set as current.</description></item>
	/// </list>
	/// <para>
	/// <b>Usage:</b>
	/// </para>
	/// <code>
	/// services.AddMessagePackSerializer();
	/// </code>
	/// <para>
	/// <b>Note:</b> JSON (System.Text.Json) is the default serializer.
	/// Call this method to opt into MessagePack for high-performance binary serialization.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("MessagePack resolves formatters with runtime code generation and reflection, so this serializer does not run trimmed or under Native AOT.")]
	[RequiresDynamicCode("MessagePack resolves formatters with runtime code generation, so this serializer does not run under Native AOT.")]
	public static IServiceCollection AddMessagePackSerializer(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var serializer = new MessagePackSerializer();

		return services.SetCurrentSerializer(SerializerIds.MessagePack, serializer, "MessagePack");
	}

	/// <summary>
	/// Adds MessagePack as the binary serializer with custom options.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="options"> Custom MessagePack serializer options. </param>
	/// <returns> The service collection for method chaining. </returns>
	[RequiresUnreferencedCode("MessagePack resolves formatters with runtime code generation and reflection, so this serializer does not run trimmed or under Native AOT.")]
	[RequiresDynamicCode("MessagePack resolves formatters with runtime code generation, so this serializer does not run under Native AOT.")]
	public static IServiceCollection AddMessagePackSerializer(
		this IServiceCollection services,
		MessagePack.MessagePackSerializerOptions options)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(options);

		var serializer = new MessagePackSerializer(options);

		return services.SetCurrentSerializer(SerializerIds.MessagePack, serializer, "MessagePack");
	}
}
