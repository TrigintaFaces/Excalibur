// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Mqtt;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MQTTnet;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registration helpers for the MQTT transport.
/// </summary>
public static class MqttTransportServiceCollectionExtensions
{
	/// <summary>
	/// Registers a named MQTT transport: the keyed <see cref="ITransportSender"/>/<see cref="ITransportReceiver"/>,
	/// the connection provider, and validated <see cref="MqttOptions"/>. Keying by <paramref name="name"/> lets
	/// multiple transports coexist — consumers resolve via <c>GetRequiredKeyedService&lt;ITransportSender&gt;(name)</c>
	/// (the framework's multi-transport convention, matching every other transport).
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="name">The transport name — the service key used to resolve the sender/receiver.</param>
	/// <param name="configure">Configures the MQTT connection options.</param>
	/// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
	public static IServiceCollection AddMqttTransport(
		this IServiceCollection services,
		string name,
		Action<MqttOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<MqttOptions>(name)
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<MqttOptions>, MqttOptionsValidator>());

		services.TryAddKeyedSingleton<IMqttConnectionProvider>(name, (sp, _) =>
		{
			var options = sp.GetRequiredService<IOptionsMonitor<MqttOptions>>().Get(name);
			return new MqttConnectionProvider(options);
		});

		services.TryAddKeyedProtectedSender(name, (sp, _) =>
		{
			var provider = sp.GetRequiredKeyedService<IMqttConnectionProvider>(name);
			var options = sp.GetRequiredService<IOptionsMonitor<MqttOptions>>().Get(name);
			var logger = sp.GetRequiredService<ILogger<MqttTransportSender>>();
			var cloudEventEncoder = sp.GetService<ICloudEventEncoder<MqttApplicationMessage>>();
			ITransportSender sender = new MqttTransportSender(provider, options, logger, cloudEventEncoder);

			// With no MQTT CloudEvents binding registered, the sender has nothing to consume a message's
			// attached CloudEvent, and would publish it as a user property. The shared structured encoder
			// consumes it instead; with a binding registered, the sender's own binding stays in charge.
			return cloudEventEncoder is null ? sender.WithCloudEventEncoding() : sender;
		});

		services.TryAddKeyedProtectedReceiver(name, (sp, _) =>
		{
			var provider = sp.GetRequiredKeyedService<IMqttConnectionProvider>(name);
			var options = sp.GetRequiredService<IOptionsMonitor<MqttOptions>>().Get(name);
			var logger = sp.GetRequiredService<ILogger<MqttTransportReceiver>>();

			// Decoding is applied unconditionally: the decoder is total, so a message carrying no
			// CloudEvents markers is returned untouched. Gating this on a second opt-in is what would
			// leave receive asymmetric with send in the other direction.
			return new MqttTransportReceiver(provider, options, logger).WithCloudEventDecoding(CloudEventBinding.Mqtt);
		});

		return services;
	}
}
