// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods on <see cref="ISagaBuilder"/> for configuring saga sub-features.
/// </summary>
public static class SagaBuilderExtensions
{
	/// <summary>
	/// Adds saga event coordination services: the saga coordinator and the
	/// <see cref="SagaHandlingMiddleware"/>. The saga store is NOT registered here — register a
	/// persistent provider or call <see cref="WithInMemoryStore"/> to opt into the in-memory store.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <returns>The saga builder for chaining.</returns>
	/// <remarks>
	/// <para>
	/// This is equivalent to calling <see cref="DispatchOrchestrationExtensions.AddExcaliburOrchestration"/>
	/// but integrated into the builder pattern for discoverability.
	/// </para>
	/// <para>
	/// The coordination middleware runs at the <see cref="Excalibur.Dispatch.DispatchMiddlewareStage.End"/>
	/// stage and processes <see cref="Excalibur.Dispatch.ISagaEvent"/> messages
	/// through the <see cref="SagaCoordinator"/>.
	/// </para>
	/// </remarks>
	public static ISagaBuilder WithCoordination(this ISagaBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		_ = builder.Services.AddExcaliburOrchestration();

		return builder;
	}

	/// <summary>
	/// Explicitly opts into the in-memory saga store as the default <see cref="Excalibur.Dispatch.Messaging.ISagaStore"/>.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <returns>The saga builder for chaining.</returns>
	/// <remarks>
	/// The in-memory store is never registered implicitly: it loses all in-flight saga state on
	/// restart or scale-out, so it must be an explicit opt-in rather than a silent production default. For
	/// production, register a persistent provider instead. Equivalent to
	/// <see cref="SagaServiceCollectionExtensions.AddInMemorySagaStore"/>.
	/// </remarks>
	public static ISagaBuilder WithInMemoryStore(this ISagaBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		_ = builder.Services.AddInMemorySagaStore();

		return builder;
	}

	/// <summary>
	/// Adds saga timeout delivery services with in-memory storage.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <param name="configure">Optional action to configure timeout options.</param>
	/// <returns>The saga builder for chaining.</returns>
	/// <remarks>
	/// This registers the <see cref="Excalibur.Saga.Storage.InMemorySagaTimeoutStore"/> as the default
	/// timeout store when no timeout store is registered yet. For production use, register a durable
	/// store (for example through the SQL Server saga provider) before calling this method. Startup
	/// throws when the in-memory timeout store is paired with a saga store that is not in-memory, unless
	/// <see cref="SagaTimeoutOptions.AllowVolatileTimeoutStore"/> is set.
	/// </remarks>
	public static ISagaBuilder WithTimeouts(
		this ISagaBuilder builder,
		Action<SagaTimeoutOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		if (configure is not null)
		{
			_ = builder.Services.AddSagaTimeoutDelivery(configure);
		}
		else
		{
			_ = builder.Services.AddSagaTimeoutDelivery();
		}

		return builder;
	}

	/// <summary>
	/// Adds saga telemetry instrumentation for OpenTelemetry metrics and tracing.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <returns>The saga builder for chaining.</returns>
	/// <remarks>
	/// <para>
	/// Consumers still need to configure OpenTelemetry SDK to collect the metrics and traces:
	/// </para>
	/// <code>
	/// services.AddOpenTelemetry()
	///     .WithMetrics(m => m.AddMeter("Excalibur.Dispatch.Sagas"))
	///     .WithTracing(t => t.AddSource("Excalibur.Dispatch.Sagas"));
	/// </code>
	/// </remarks>
	public static ISagaBuilder WithInstrumentation(this ISagaBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		_ = builder.Services.AddSagaInstrumentation();

		return builder;
	}
	/// <summary>
	/// Configures <see cref="SagaOptions"/> from the builder.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <param name="configure">Configures the saga options.</param>
	/// <returns>The same builder for chaining.</returns>
	/// <remarks>
	/// Named <c>WithOptions</c> to match <c>IDispatchBuilder.WithOptions</c> and
	/// <c>ILeaderElectionBuilder.WithOptions</c> rather than inventing a third spelling for the same idea.
	/// It exists so the builder is a complete entry point: <c>AddSagas</c> previously carried a second
	/// overload taking <c>Action&lt;SagaOptions&gt;</c>, and because C# does not use a statement lambda's
	/// body for overload resolution, the natural call bound to that one and failed with an error naming a
	/// type the consumer never wrote. One entry point cannot be ambiguous with itself.
	/// </remarks>
	public static ISagaBuilder WithOptions(this ISagaBuilder builder, Action<SagaOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		_ = builder.Services.Configure(configure);
		return builder;
	}
}
