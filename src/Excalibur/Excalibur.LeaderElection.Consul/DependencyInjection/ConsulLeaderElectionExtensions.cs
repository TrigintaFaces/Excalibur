// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Consul;

using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Microsoft.Extensions.Logging;
using Excalibur.LeaderElection.Consul;
using Excalibur.LeaderElection.Diagnostics;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Consul-based leader election directly on <see cref="IServiceCollection"/>.
/// </summary>
public static class ConsulLeaderElectionExtensions
{
	/// <summary>
	/// Adds Consul-based leader election services to the service collection using a fluent builder.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Configuration action for the Consul builder.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// To populate the options from configuration, call
	/// <c>services.AddOptions&lt;ConsulLeaderElectionOptions&gt;().BindConfiguration("Section:Path")</c>
	/// alongside this registration. Configuration binding is reflective, so it is not trim- or
	/// native-AOT-safe; doing it at your own call site puts the warning where the trimmer can see it
	/// rather than on this method, which is otherwise trim-safe.
	/// </remarks>
	public static IServiceCollection AddConsulLeaderElection(
		this IServiceCollection services,
		Action<ILeaderElectionConsulBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		var consulBuilder = new LeaderElectionConsulBuilder();
		configure(consulBuilder);

		RegisterOptionsAndServices(services, consulBuilder);
		ConsulElectionRegistration.RegisterSingletonElectionAndGate(services, consulBuilder.ResourceNameValue);

		return services;
	}

	/// <summary>
	/// Adds a singleton leader election instance for a specific resource.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="resourceName">The resource name to elect a leader for.</param>
	/// <param name="candidateId">Optional candidate ID.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddConsulLeaderElectionForResource(
		this IServiceCollection services,
		string resourceName,
		string? candidateId = null)
	{
		_ = services.AddSingleton(provider =>
		{
			var factory = provider.GetRequiredService<ILeaderElectionFactory>();
			return factory.CreateElection(resourceName, candidateId);
		});

		// Fencing is default-ON for a framework-protected outbox: this overload makes an ILeaderElection
		// resolvable, which is the multi-instance signal, so the outbox drain is gated automatically rather
		// than through an easily-forgotten second opt-in. Idempotent via TryAdd, so an explicit
		// outbox.WithLeaderElection() composes with it; AsSingleWriter() is the single-writer opt-out.
		OutboxBuilderLeaderElectionExtensions.RegisterOutboxLeaderGate(services);

		return services;
	}

	/// <summary>
	/// Adds a singleton health-based leader election instance for a specific resource.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="resourceName">The resource name to elect a leader for.</param>
	/// <param name="candidateId">Optional candidate ID.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddConsulHealthBasedLeaderElectionForResource(
		this IServiceCollection services,
		string resourceName,
		string? candidateId = null)
	{
		_ = services.AddSingleton(provider =>
		{
			var factory = provider.GetRequiredService<ILeaderElectionFactory>();
			return factory.CreateHealthBasedElection(resourceName, candidateId);
		});

		// Fencing is default-ON for a framework-protected outbox: this overload makes an ILeaderElection
		// resolvable, which is the multi-instance signal, so the outbox drain is gated automatically rather
		// than through an easily-forgotten second opt-in. Idempotent via TryAdd, so an explicit
		// outbox.WithLeaderElection() composes with it; AsSingleWriter() is the single-writer opt-out.
		OutboxBuilderLeaderElectionExtensions.RegisterOutboxLeaderGate(services);

		return services;
	}

	private static void RegisterOptionsAndServices(
		IServiceCollection services,
		LeaderElectionConsulBuilder consulBuilder)
	{
		// Configure options from builder state
		var optionsBuilder = services.AddOptions<ConsulLeaderElectionOptions>();
		optionsBuilder.Configure(opt =>
		{
			if (consulBuilder.AddressValue is not null)
			{
				opt.ConsulAddress = consulBuilder.AddressValue;
			}

			if (consulBuilder.TokenValue is not null)
			{
				opt.Token = consulBuilder.TokenValue;
			}

			if (consulBuilder.DatacenterValue is not null)
			{
				opt.Datacenter = consulBuilder.DatacenterValue;
			}

			if (consulBuilder.SessionTtlValue.HasValue)
			{
				opt.SessionTTL = consulBuilder.SessionTtlValue.Value;
			}

			if (consulBuilder.LockKeyValue is not null)
			{
				opt.KeyPrefix = consulBuilder.LockKeyValue;
			}
		});

		optionsBuilder.ValidateOnStart();

		// Register cross-property validators
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ConsulLeaderElectionOptions>, ConsulLeaderElectionOptionsValidator>());

		// Register Consul client if not already registered
		services.TryAddSingleton<IConsulClient>(provider =>
		{
			var options = provider.GetRequiredService<IOptions<ConsulLeaderElectionOptions>>();
			return new ConsulClient(config =>
			{
				if (!string.IsNullOrEmpty(options.Value.ConsulAddress))
				{
					config.Address = new Uri(options.Value.ConsulAddress);
				}

				if (!string.IsNullOrEmpty(options.Value.Datacenter))
				{
					config.Datacenter = options.Value.Datacenter;
				}

				if (!string.IsNullOrEmpty(options.Value.Token))
				{
					config.Token = options.Value.Token;
				}
			});
		});

		// Register the factory with telemetry wrapping
		_ = services.AddMetrics();
		_ = services.AddSingleton<ILeaderElectionFactory>(sp =>
		{
			var fencing = sp.SelectClaimMintingIssuer<ConsulFencingTokenProvider>("Consul");
			var inner = new ConsulLeaderElectionFactory(
                sp.GetRequiredService<IOptions<ConsulLeaderElectionOptions>>(),
                sp.GetService<IConsulClient>(),
                sp.GetService<ILoggerFactory>(),
                fencing,
                sp.GetService<IMessageFailureClassifier>())
            {
                NativeFencing = fencing as ConsulFencingTokenProvider,
            };
			return TelemetryLeaderElectionFactory.CreateOwned(inner, sp.GetRequiredService<IMeterFactory>(), "Consul");
		});

		// Fencing is on by default: a stalled ex-leader's writes landing after a new leader is
		// elected is silent data corruption, so the safe posture is auto-registering the store's arbitrated
		// provider rather than requiring a second, easily-forgotten AddConsulFencingTokenProvider() +
		// WithFencingTokens() call. WithoutFencingTokens() opts out.
		services.TryAddDefaultFencingTokenIssuer(sp =>
			ActivatorUtilities.CreateInstance<ConsulFencingTokenProvider>(sp));
	}
}
