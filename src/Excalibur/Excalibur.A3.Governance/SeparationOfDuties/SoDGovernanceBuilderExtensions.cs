// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.A3.Authorization;
using Excalibur.A3.Governance;
using Excalibur.A3.Governance.SeparationOfDuties;
using Excalibur.A3.Governance.Stores.InMemory;
using Excalibur.Dispatch;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Separation of Duties services on <see cref="IGovernanceBuilder"/>.
/// </summary>
public static class SoDGovernanceBuilderExtensions
{
	/// <summary>
	/// Adds Separation of Duties services to the governance builder.
	/// </summary>
	/// <param name="builder">The governance builder.</param>
	/// <param name="configure">Optional delegate to configure <see cref="SoDOptions"/>.</param>
	/// <returns>The <see cref="IGovernanceBuilder"/> for fluent chaining.</returns>
	/// <remarks>
	/// <para>
	/// Registers <see cref="ISoDPolicyStore"/> with an in-memory fallback store.
	/// Override with a persistent store implementation via DI replacement.
	/// </para>
	/// <code>
	/// services.AddExcaliburA3Core()
	///     .AddGovernance(g => g
	///         .AddSeparationOfDuties(opts =>
	///         {
	///             opts.MinimumEnforcementSeverity = SoDSeverity.Critical;
	///             opts.DetectiveScanInterval = TimeSpan.FromHours(12);
	///         }));
	/// </code>
	/// </remarks>
	public static IGovernanceBuilder AddSeparationOfDuties(
		this IGovernanceBuilder builder,
		Action<SoDOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		// Register options with validation
		var optionsBuilder = builder.Services.AddOptions<SoDOptions>();
		if (configure is not null)
		{
			optionsBuilder.Configure(configure);
		}

		optionsBuilder.ValidateOnStart();

		// Register AOT-safe validator
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SoDOptions>, SoDOptionsValidator>());

		return builder.AddSeparationOfDutiesCore();
	}

	/// <summary>
	/// Adds Separation of Duties services using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="builder">The governance builder.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="SoDOptions"/>.</param>
	/// <returns>The <see cref="IGovernanceBuilder"/> for fluent chaining.</returns>
	public static IGovernanceBuilder AddSeparationOfDuties(
		this IGovernanceBuilder builder,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = builder.Services.AddOptions<SoDOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		// Register AOT-safe validator
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SoDOptions>, SoDOptionsValidator>());

		return builder.AddSeparationOfDutiesCore();
	}

	private static IGovernanceBuilder AddSeparationOfDutiesCore(this IGovernanceBuilder builder)
	{
		// Fallback in-memory store (overridable)
		builder.Services.TryAddSingleton<ISoDPolicyStore, InMemorySoDPolicyStore>();

		// Registering SoD enforcement is a statement that it should enforce something. A store that loads
		// zero policies makes every check answer "no conflicts", so that state fails at boot rather than
		// passing silently at evaluation time. The evaluator's hot path is deliberately unchanged.
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, SoDPolicyPresenceStartupCheck>());

		// Default evaluator (overridable)
		builder.Services.TryAddSingleton<ISoDEvaluator, DefaultSoDEvaluator>();

		// THE ENFORCEMENT POINT: every grant written through IGrantStore is checked before it is written. The
		// preventive middleware below is an early rejection that decides through the same evaluator and the same
		// severity rule, so the two cannot disagree; the startup check refuses a host whose grant store was
		// registered after this call and so would bypass the write check.
		DecorateGrantStore(builder.Services);
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, SoDGrantWriteEnforcementStartupCheck>());

		// Preventive middleware (opt-in via EnablePreventiveEnforcement)
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IDispatchMiddleware, SoDPreventiveMiddleware>());

		// Detective scanning background service (opt-in via EnableDetectiveScanning)
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, SoDDetectiveScanService>());

		return builder;
	}

	private static void DecorateGrantStore(IServiceCollection services)
	{
		var existing = services.LastOrDefault(static d => d.ServiceType == typeof(IGrantStore) && !d.IsKeyedService);
		if (existing is null || services.Any(static d => d.ServiceType == typeof(SoDGrantWriteEnforcementMarker)))
		{
			return;
		}

		_ = services.Remove(existing);
		services.Add(ServiceDescriptor.Describe(
			typeof(IGrantStore),
			sp => new SoDEnforcingGrantStore(CreateInner<IGrantStore>(sp, existing), sp),
			existing.Lifetime));

		// The activity-group grant contract inserts grants too. When it resolves through the grant store (the
		// shape UseGrantStore registers) the decorated grant store already hands it out enforced, and Wrap does
		// not wrap twice; a separately registered store is decorated here.
		var activityGroupGrants = services.LastOrDefault(static d => d.ServiceType == typeof(IActivityGroupGrantStore) && !d.IsKeyedService);
		if (activityGroupGrants is not null)
		{
			_ = services.Remove(activityGroupGrants);
			services.Add(ServiceDescriptor.Describe(
				typeof(IActivityGroupGrantStore),
				sp => SoDEnforcingActivityGroupGrantStore.Wrap(CreateInner<IActivityGroupGrantStore>(sp, activityGroupGrants), sp),
				activityGroupGrants.Lifetime));
		}

		services.AddSingleton<SoDGrantWriteEnforcementMarker>();
	}

	private static TService CreateInner<TService>(IServiceProvider sp, ServiceDescriptor descriptor)
		where TService : class
	{
		if (descriptor.GetImplementationInstance() is TService instance)
		{
			return instance;
		}

		if (descriptor.GetImplementationFactory() is { } factory)
		{
			return (TService)factory(sp);
		}

		return (TService)ActivatorUtilities.CreateInstance(sp, descriptor.GetImplementationType()!);
	}

	/// <summary>Records that the grant store has been decorated, so a second registration does not wrap it twice.</summary>
	private sealed class SoDGrantWriteEnforcementMarker;
}
