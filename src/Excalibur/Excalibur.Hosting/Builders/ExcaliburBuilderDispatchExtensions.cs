// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Hosting.Builders;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for bridging <see cref="IExcaliburBuilder"/> to <see cref="IDispatchBuilder"/>
/// for unified dispatch pipeline configuration within the Excalibur builder.
/// </summary>
public static class ExcaliburBuilderDispatchExtensions
{
	/// <summary>
	/// Adds the Dispatch messaging pipeline within the Excalibur builder, registering exactly what
	/// <paramref name="configure"/> names.
	/// </summary>
	/// <param name="builder">The Excalibur builder.</param>
	/// <param name="configure">Configures the dispatch pipeline. It takes over handler registration: only the handlers it names are registered, and nothing is discovered by scanning.</param>
	/// <returns>The Excalibur builder for fluent configuration.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
	/// <remarks>
	/// <para>
	/// Bridges the Excalibur unified builder to the Dispatch pipeline builder, keeping the
	/// <c>Add*</c> registration verb consistent with peer subsystem registration methods
	/// (<c>AddEventSourcing</c>, <c>AddOutbox</c>, <c>AddCdc</c>, <c>AddSagas</c>,
	/// <c>AddIdentityMap</c>, <c>AddLeaderElection</c>): registration uses <c>Add*</c>, while
	/// pipeline/middleware ordering uses <c>Use*</c>:
	/// </para>
	/// <code>
	/// services.AddExcalibur(excalibur => excalibur
	///     .AddDispatch(dispatch => dispatch.AddDiscoveredHandlers())
	///     .AddEventSourcing(es => es.UseSqlServer(opts => opts.ConnectionString(connectionString)))
	///     .AddOutbox(outbox => outbox.UseSqlServer(sql => sql.ConnectionString(connectionString))));
	/// </code>
	/// <para>
	/// This overload carries NO trimming or ahead-of-time annotation, and that is the point of it being
	/// separate: a composition registering source-generated handlers reflects over nothing, so it must be
	/// publishable warning-clean. What is reached THROUGH it still reports for itself — naming an
	/// assembly to scan inside <paramref name="configure"/> reaches an annotated method and is reported
	/// there, where the consumer can see which call cost them the guarantee.
	/// </para>
	/// <para>
	/// Use <see cref="AddDispatch(IExcaliburBuilder)"/> instead to discover handlers by scanning the
	/// entry assembly; it is annotated, because it does.
	/// </para>
	/// <para>
	/// The standalone <c>services.AddDispatch()</c> remains available as a shortcut for simple
	/// MediatR-replacement scenarios that do not compose the Excalibur application framework.
	/// </para>
	/// </remarks>
	public static IExcaliburBuilder AddDispatch(
		this IExcaliburBuilder builder,
		Action<IDispatchBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		_ = builder.Services.AddDispatch(configure);

		return builder;
	}

	/// <summary>
	/// Adds the Dispatch messaging pipeline within the Excalibur builder, discovering handlers by
	/// scanning the entry assembly.
	/// </summary>
	/// <param name="builder">The Excalibur builder.</param>
	/// <returns>The Excalibur builder for fluent configuration.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is <see langword="null"/>.</exception>
	/// <remarks>
	/// <para>
	/// The scan is why this overload is annotated: it enumerates the entry assembly's types at run time,
	/// so trimming may have removed a handler it would have found and ahead-of-time compilation has no
	/// metadata to find one with. The annotations are therefore honest about what this call does, rather
	/// than about what the Dispatch pipeline is.
	/// </para>
	/// <para>
	/// For a trim-safe and ahead-of-time-safe composition use
	/// <see cref="AddDispatch(IExcaliburBuilder, Action{IDispatchBuilder})"/> and register handlers with
	/// the source generator's <c>AddDiscoveredHandlers()</c>.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Discovers handlers by scanning the entry assembly, whose types trimming may remove. Pass a configure action and register handlers with AddDiscoveredHandlers() for a trim-safe composition.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Discovers handlers by scanning the entry assembly and constructs typed invokers at run time. Pass a configure action and register handlers with AddDiscoveredHandlers() for an ahead-of-time-safe composition.")]
	public static IExcaliburBuilder AddDispatch(this IExcaliburBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		_ = builder.Services.AddDispatch(static d => d.AddHandlersFromEntryAssembly());

		return builder;
	}
}
