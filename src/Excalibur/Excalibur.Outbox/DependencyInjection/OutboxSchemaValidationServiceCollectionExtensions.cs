// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox;
using Excalibur.Outbox.DependencyInjection;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Opts a host into verifying, at start-up, that the outbox table carries the columns its statements bind.
/// </summary>
/// <remarks>
/// Opt-in, and nothing changes when it is not called. A consumer who provisions schema out of band, or does
/// not want a start-up round trip to the database, registers nothing and pays nothing.
/// </remarks>
public static class OutboxSchemaValidationServiceCollectionExtensions
{
	/// <summary>
	/// Adds the start-up check that the configured outbox table carries every column the store's statements
	/// bind. Idempotent, and a no-op at run time for a store that cannot verify its own schema.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// <para>
	/// A table that exists and is missing a column stops the host, naming the columns and the script that
	/// declares them. A table the catalog does not show, and a catalog that cannot be read, are reported at
	/// error level and the host starts: no store creates its own outbox table, so an absent table cannot be
	/// told apart here from one a later start-up step is about to create, and an unreachable database says
	/// nothing about the schema.
	/// </para>
	/// <para>
	/// The check cannot be an <c>IValidateOptions</c> rule — those run synchronously and inspect the
	/// configured values, not the deployment those values point at — and it cannot be a health check, since
	/// a host is already accepting work by the time the first probe returns.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddOutboxSchemaValidation(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, OutboxSchemaValidationHostedService>());

		// Asked through GetService rather than a type test, so a decorator that forwards capabilities is
		// probed and a store that offers no probe is skipped rather than refused on its behalf. A type test
		// would report the decorator's own interface list and hide the capability of the store beneath it.
		services.TryAddSingleton(new OutboxSchemaProbeSource(static provider =>
			provider.GetKeyedService<IOutboxStore>("default")?.GetService(typeof(IOutboxSchemaProbe))
				as IOutboxSchemaProbe));

		return services;
	}
}
