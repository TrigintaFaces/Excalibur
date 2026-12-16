// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Opts a host into verifying, at start-up, that the event store's and the snapshot store's tables carry the
/// columns their statements bind.
/// </summary>
/// <remarks>
/// <para>
/// Both are opt-in and neither changes anything when it is not called. A consumer who provisions schema out
/// of band, runs against a read-only replica, or simply does not want a start-up round trip to the database
/// registers nothing and pays nothing.
/// </para>
/// <para>
/// The check cannot be an <c>IValidateOptions</c> rule: those run synchronously and inspect the configured
/// values, not the deployment those values point at. It cannot be a health check either, because a host is
/// already serving traffic by the time the first probe returns. A hosted service is the moment that works —
/// the host refuses to start rather than failing the first append.
/// </para>
/// </remarks>
public static class StoreSchemaValidationServiceCollectionExtensions
{
	/// <summary>
	/// Adds the start-up check that the registered event store's table carries every column its statements
	/// bind. Idempotent, and a no-op at run time for a store that cannot verify its own schema.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// A table that exists and is missing a column stops the host, naming the columns and the script that
	/// declares them. A table the catalog does not show, and a catalog that cannot be read, are reported at
	/// error level and the host starts: no relational store creates its own table, so an absent table cannot
	/// be told apart here from one a later start-up step is about to create, and an unreachable database says
	/// nothing about the schema.
	/// </remarks>
	public static IServiceCollection AddEventStoreSchemaValidation(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		AddProbeSource(services, static provider =>
			provider.GetKeyedService<IEventStore>("default")?.GetService(typeof(IStoreSchemaProbe)) as IStoreSchemaProbe);

		return services;
	}

	/// <summary>
	/// Adds the start-up check that the registered snapshot store's table carries every column its statements
	/// bind. Idempotent, and a no-op at run time for a store that cannot verify its own schema.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// Outcomes are those of <see cref="AddEventStoreSchemaValidation"/>. A stale snapshot table is the
	/// quieter of the two faults and not the smaller one: a snapshot read that fails is recoverable by
	/// replaying the stream, while a snapshot write that fails surfaces on an append the caller believed had
	/// already succeeded.
	/// </remarks>
	public static IServiceCollection AddSnapshotStoreSchemaValidation(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		AddProbeSource(services, static provider =>
			provider.GetKeyedService<ISnapshotStore>("default")?.GetService(typeof(IStoreSchemaProbe)) as IStoreSchemaProbe);

		return services;
	}

	private static void AddProbeSource(IServiceCollection services, Func<IServiceProvider, IStoreSchemaProbe?> resolve)
	{
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, StoreSchemaValidationHostedService>());

		// Asked through GetService rather than a type test, so a decorator that forwards capabilities is
		// probed and a replacement store that offers no probe is skipped. A type test would report the
		// decorator's own interface list and hide the capability of the store beneath it.
		services.AddSingleton(new StoreSchemaProbeSource(resolve));
	}
}
