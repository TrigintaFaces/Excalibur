// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.Diagnostics;
using Excalibur.LeaderElection.Postgres;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Postgres leader election services.
/// </summary>
public static class PostgresLeaderElectionExtensions
{
	/// <summary>
	/// Adds Postgres advisory lock-based leader election to the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureOptions">Action to configure Postgres leader election options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// <para>
	/// This method registers <see cref="PostgresLeaderElection"/> as the implementation of
	/// <see cref="ILeaderElection"/>, wrapped in a <see cref="TelemetryLeaderElection"/> decorator.
	/// </para>
	/// <para>
	/// Uses Postgres session-level advisory locks (<c>pg_try_advisory_lock</c>) for coordination.
	/// The lock is automatically released when the connection is closed or drops.
	/// </para>
	/// <para>
	/// Example usage:
	/// <code>
	/// services.AddPostgresLeaderElection(options =>
	/// {
	///     options.ConnectionString = "Host=localhost;Database=myapp;";
	///     options.LockKey = 12345;
	/// });
	/// </code>
	/// </para>
	/// </remarks>
	public static IServiceCollection AddPostgresLeaderElection(
		this IServiceCollection services,
		Action<PostgresLeaderElectionOptions> configureOptions)
	{
		return services.AddPostgresLeaderElection(configureOptions, _ => { });
	}

	/// <summary>
	/// Adds Postgres advisory lock-based leader election to the service collection with
	/// additional leader election configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureOptions">Action to configure Postgres leader election options.</param>
	/// <param name="configureElection">Action to configure general leader election options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddPostgresLeaderElection(
		this IServiceCollection services,
		Action<PostgresLeaderElectionOptions> configureOptions,
		Action<LeaderElectionOptions> configureElection)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configureOptions);
		ArgumentNullException.ThrowIfNull(configureElection);

		_ = services.AddOptions<PostgresLeaderElectionOptions>()
			.Configure(configureOptions)
			.ValidateOnStart();

		_ = services.AddOptions<LeaderElectionOptions>()
			.Configure(configureElection)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<PostgresLeaderElectionOptions>, PostgresLeaderElectionOptionsValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<LeaderElectionOptions>, LeaderElectionOptionsValidator>());

		services.TryAddSingleton(sp => new PostgresLeaderElectionContext
        {
            FailureClassifier = sp.GetService<Excalibur.Dispatch.IMessageFailureClassifier>(),
        });

        // Explicit construction preserves optional fencing and context policy even when no
        // IFencingTokenIssuer service exists; no constructor-selection ambiguity is required.
        services.TryAddSingleton(sp => new PostgresLeaderElectionFactory(
            sp.GetRequiredService<IOptions<PostgresLeaderElectionOptions>>(),
            sp.GetRequiredService<IOptions<LeaderElectionOptions>>(),
            sp.GetRequiredService<ILoggerFactory>(), PostgresFencingTokenProvider.SelectIssuer(sp),
            sp.GetService<PostgresLeaderElectionContext>()));
        PostgresLeaderElectionFactoryRegistration.Register(services);

        services.TryAddSingleton(sp =>
		{
			var pgOptions = sp.GetRequiredService<IOptions<PostgresLeaderElectionOptions>>();
			var electionOptions = sp.GetRequiredService<IOptions<LeaderElectionOptions>>();
			var logger = sp.GetRequiredService<ILogger<PostgresLeaderElection>>();
			// optional fencing-token provider (fencing is on by default; null only when the consumer
			// called WithoutFencingTokens() â†’ no fencing).
			var fencingTokenProvider = PostgresFencingTokenProvider.SelectIssuer(sp);
			return new PostgresLeaderElection(pgOptions, electionOptions, logger, fencingTokenProvider, sp.GetService<TimeProvider>(),
                sp.GetService<PostgresLeaderElectionContext>());
		});

		_ = services.AddMetrics();
		services.AddKeyedSingleton<ILeaderElection>("postgres", (sp, _) =>
		{
			var inner = sp.GetRequiredService<PostgresLeaderElection>();
			return TelemetryLeaderElection.CreateOwned(inner, sp.GetRequiredService<IMeterFactory>(), "Postgres");
		});
		services.TryAddKeyedSingleton<ILeaderElection>("default", (sp, _) =>
			sp.GetRequiredKeyedService<ILeaderElection>("postgres"));

		// Also register unkeyed. Consumers of a single leader election resolve ILeaderElection directly â€”
		// including the outbox leader gate â€” and a keyed registration does not satisfy an unkeyed request.
		// Without this, a host that registers leader election here resolves nothing and drains unfenced.
		// TryAdd, so a consumer's own unkeyed registration still wins.
		services.TryAddSingleton<ILeaderElection>(sp =>
			sp.GetRequiredKeyedService<ILeaderElection>("default"));

		// Fencing is default-ON for a framework-protected outbox: registering a leader election is the
		// multi-instance signal, so the outbox drain is gated automatically rather than through an
		// easily-forgotten second opt-in. Without this, a host that wires its election here resolves no
		// gate and every instance drains concurrently â€” the coordination guarantee the election was added
		// to provide, silently absent. Idempotent via TryAdd, so an explicit outbox.WithLeaderElection()
		// composes with it. A single-active-writer topology opts the outbox out with AsSingleWriter().
		OutboxBuilderLeaderElectionExtensions.RegisterOutboxLeaderGate(services);

		// Fencing is on by default: a stalled ex-leader's writes landing after a new leader is
		// elected is silent data corruption, so the safe posture is auto-registering the store's arbitrated
		// provider rather than requiring a second, easily-forgotten AddPostgresFencingTokenProvider() +
		// WithFencingTokens() call. WithoutFencingTokens() opts out.
		services.TryAddDefaultFencingTokenIssuer(sp =>
			new PostgresFencingTokenProvider(sp.GetRequiredService<IOptions<PostgresLeaderElectionOptions>>().Value.ConnectionString));

		return services;
	}
}
