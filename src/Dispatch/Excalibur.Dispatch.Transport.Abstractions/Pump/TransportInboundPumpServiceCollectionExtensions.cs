// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the framework's inbound pump for a transport.
/// </summary>
public static class TransportInboundPumpServiceCollectionExtensions
{
	/// <summary>
	/// Receives from the transport registered under <paramref name="transportName"/>, dispatches each message
	/// to its handlers through the normal pipeline, and settles it.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="transportName">The name the transport's <see cref="ITransportReceiver"/> is registered under.</param>
	/// <param name="configure">Configures the endpoint's <see cref="TransportConsumerOptions"/>.</param>
	/// <returns>The service collection.</returns>
	/// <remarks>
	/// The pump refuses to start when the transport reports no dead-letter destination, because a message that
	/// fails for good would otherwise be discarded. Handlers must be idempotent: delivery is at least once.
	/// </remarks>
	public static IServiceCollection AddTransportInboundPump(
		this IServiceCollection services,
		string transportName,
		Action<TransportConsumerOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var builder = services.AddOptions<TransportConsumerOptions>(transportName).ValidateOnStart();
		if (configure is not null)
		{
			_ = builder.Configure(configure);
		}

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<TransportConsumerOptions>, TransportConsumerOptionsValidator>());

		_ = services.AddSingleton<IHostedService>(sp => new TransportInboundPump(
			transportName,
			sp,
			sp.GetRequiredService<IOptionsMonitor<TransportConsumerOptions>>(),
			sp.GetService<TimeProvider>(),
			sp.GetRequiredService<ILogger<TransportInboundPump>>()));

		return services;
	}

	/// <summary>
	/// Registers, keyed by <paramref name="name"/>, an <see cref="ITransportInboundDispatcher"/> that runs
	/// messages a serverless trigger received through the inbound pump's dispatch and settlement rules.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="name">The endpoint name: the key to resolve the dispatcher by and the name of its options.</param>
	/// <param name="configure">Configures the endpoint's <see cref="TransportConsumerOptions"/>.</param>
	/// <returns>The service collection.</returns>
	/// <remarks>
	/// The trigger settles each message by the returned action and supplies the delivery count that bounds
	/// attempts. Handlers must be idempotent: delivery is at least once.
	/// </remarks>
	public static IServiceCollection AddTransportInboundDispatcher(
		this IServiceCollection services,
		string name,
		Action<TransportConsumerOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		var builder = services.AddOptions<TransportConsumerOptions>(name).ValidateOnStart();
		if (configure is not null)
		{
			_ = builder.Configure(configure);
		}

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<TransportConsumerOptions>, TransportConsumerOptionsValidator>());

		_ = services.AddKeyedSingleton<ITransportInboundDispatcher>(name, (sp, _) => new TransportInboundDispatcher(
			name,
			sp,
			sp.GetRequiredService<IOptionsMonitor<TransportConsumerOptions>>().Get(name),
			sp.GetService<TimeProvider>(),
			sp.GetRequiredService<ILogger<TransportInboundDispatcher>>()));

		return services;
	}
}
