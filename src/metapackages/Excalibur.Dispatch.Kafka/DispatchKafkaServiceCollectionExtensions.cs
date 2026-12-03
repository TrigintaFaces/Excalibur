// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Transport.Kafka;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Convenience extension that bundles Excalibur.Dispatch with Kafka transport, resilience,
/// and observability into a single registration call.
/// </summary>
public static class DispatchKafkaServiceCollectionExtensions
{
	/// <summary>
	/// Registers Excalibur.Dispatch with Kafka transport, Polly resilience, and OpenTelemetry observability.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureKafka">Kafka transport configuration.</param>
	/// <param name="configureDispatch">Optional additional dispatch builder configuration. Supplying it takes over handler registration: when it is omitted, handlers are discovered by scanning the entry assembly; when it is supplied, only the handlers it names are registered.</param>
	/// <returns>The service collection for chaining.</returns>
	[RequiresUnreferencedCode("Without configureDispatch, handlers are discovered by scanning the entry assembly, which trimming may remove. Supply configureDispatch and name your handlers for a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Without configureDispatch, handlers are discovered by scanning the entry assembly and typed invokers are constructed at runtime. Supply configureDispatch and name your handlers for an ahead-of-time published host.")]
	public static IServiceCollection AddDispatchKafka(
		this IServiceCollection services,
		Action<IKafkaTransportBuilder> configureKafka,
		Action<IDispatchBuilder>? configureDispatch = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configureKafka);

		// The Kafka message bus takes IPayloadSerializer, whose only registration is AddPluggableSerialization.
		// Nothing else in this bundle seats it, and the transport package deliberately does not -- it
		// treats the wire format as a consumer choice, because a transport that seated a process-wide
		// default would make the format depend on which sibling transport happened to be registered
		// first. This is the batteries-included bundle, so supplying the default is its job. All TryAdd,
		// so a consumer who registers their own serializer still wins.
		_ = services.AddPluggableSerialization();

		_ = services.AddDispatch(dispatch =>
		{
			dispatch.UseKafka(configureKafka);
			dispatch.UseResilience();
			dispatch.UseObservability();
			// The consumer supplied no configuration of their own, so nothing has named a handler and
			// nothing will. Discover them from the entry assembly, which is what this call did before the
			// lambda was synthesised. A consumer who DOES supply a lambda owns handler registration.
			if (configureDispatch is null)
			{
				_ = dispatch.AddHandlersFromEntryAssembly();
			}
			else
			{
				configureDispatch(dispatch);
			}
		});

		return services;
	}
}
