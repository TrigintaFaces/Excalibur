// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Consul;

using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Microsoft.Extensions.Logging;
using Excalibur.Dispatch.LeaderElection.DependencyInjection;
using Excalibur.LeaderElection.Consul;
using Excalibur.LeaderElection.Diagnostics;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Consul leader election on <see cref="ILeaderElectionBuilder"/>.
/// </summary>
public static class ConsulLeaderElectionBuilderExtensions
{
	/// <summary>
	/// Configures the leader election builder to use the Consul provider via a fluent builder.
	/// </summary>
	/// <param name="builder">The leader election builder.</param>
	/// <param name="configure">Configuration action for the Consul builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddLeaderElection(le =&gt;
	/// {
	///     le.UseConsul(consul =&gt;
	///     {
	///         consul.Address("http://consul:8500")
	///               .Token("my-acl-token")
	///               .LockKey("my-app/leader");
	///     });
	/// }));
	/// </code>
	/// </example>
	/// <remarks>
	/// To populate the options from configuration, call
	/// <c>services.AddOptions&lt;ConsulLeaderElectionOptions&gt;().BindConfiguration("Section:Path")</c>
	/// alongside this registration. Configuration binding is reflective, so it is not trim- or
	/// native-AOT-safe; doing it at your own call site puts the warning where the trimmer can see it
	/// rather than on this method, which is otherwise trim-safe.
	/// </remarks>
	public static ILeaderElectionBuilder UseConsul(
		this ILeaderElectionBuilder builder,
		Action<ILeaderElectionConsulBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var consulBuilder = new LeaderElectionConsulBuilder();
		configure(consulBuilder);

		RegisterOptionsAndServices(builder, consulBuilder);
		ConsulElectionRegistration.RegisterSingletonElectionAndGate(builder.Services, consulBuilder.ResourceNameValue);

		return builder;
	}

	private static void RegisterOptionsAndServices(
		ILeaderElectionBuilder builder,
		LeaderElectionConsulBuilder consulBuilder)
	{
		// Configure options from builder state
		_ = builder.Services.Configure<ConsulLeaderElectionOptions>(opt =>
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

		builder.Services.AddOptions<ConsulLeaderElectionOptions>().ValidateOnStart();

		// Register cross-property validators
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ConsulLeaderElectionOptions>, ConsulLeaderElectionOptionsValidator>());

		// Register Consul client if not already registered
		builder.Services.TryAddSingleton<IConsulClient>(provider =>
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
		_ = builder.Services.AddMetrics();
		_ = builder.Services.AddSingleton<ILeaderElectionFactory>(sp =>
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
		// WithFencingTokens() call. WithoutFencingTokens() opts out. This is the UseConsul() builder path;
		// the standalone AddConsulLeaderElection() entry point is wired separately in
		// ConsulLeaderElectionExtensions.
		builder.Services.TryAddDefaultFencingTokenIssuer(sp =>
			ActivatorUtilities.CreateInstance<ConsulFencingTokenProvider>(sp));
	}
}
